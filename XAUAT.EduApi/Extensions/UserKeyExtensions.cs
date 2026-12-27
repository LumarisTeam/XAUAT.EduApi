using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Extensions;

/// <summary>
/// 用户密钥相关接口的服务注册、限流分区与启动检查。
/// <para>
/// 这些接口的凭据在 Bearer、查询串或请求体里，套用 <c>EduCrawler</c> 会退化成「每个路径一个桶」，
/// 即所有用户共用两个并发名额。这里按凭据摘要分区；没有凭据的请求按连接来源分区，
/// 不读取 <c>X-Forwarded-For</c>，因为它可以由调用方随意填写。
/// </para>
/// </summary>
public static class UserKeyExtensions
{
    public const string ManagementPolicy = "UserKeys";
    public const string SessionPolicy = "UserKeySession";
    public const string FeedPolicy = "UserKeyFeed";
    public const string InternalPolicy = "UserKeyInternal";

    private const int MinimumServiceTokenLength = 32;

    public static IServiceCollection AddUserKeyServices(
        this IServiceCollection services, ServiceConfiguration configuration)
    {
        // 与 Luminous 的学校代码规则一致。代码不合规时签发的密钥永远无法路由，所以直接拒绝启动。
        if (!Regex.IsMatch(configuration.SchoolCode, @"\A[A-Z0-9_-]{1,20}\z"))
        {
            throw new InvalidOperationException(
                "SCHOOL_CODE 无效：必须与 Luminous 学校表中的代码一致，只能包含大写字母、数字、下划线和连字符，最多 20 个字符。");
        }

        services.AddKeyedSingleton<IDataProtectionProvider>(UserKeyProtectionProvider.ServiceKey,
            (provider, _) => new UserKeyProtectionProvider(
                provider.GetRequiredService<IDataProtectionProvider>(), configuration.UserKeysDataProtectionPath));
        services.AddScoped<CalendarService>();
        services.AddScoped<UserAccessService>();
        services.AddScoped<UserDataSyncService>();
        services.AddHostedService<UserAccessCleanupService>();
        return services;
    }

    public static void AddUserKeyPolicies(this RateLimiterOptions options)
    {
        options.AddPolicy(ManagementPolicy, context => Limit(ManagementPartition(context), 4, 16));
        options.AddPolicy(SessionPolicy, context => Limit(SessionPartition(context), 4, 16));
        options.AddPolicy(FeedPolicy, context => Limit(FeedPartition(context), 4, 16));
        options.AddPolicy(InternalPolicy, context => context.Request.HasValidServiceCredential()
            ? Limit("service", 64, 1024)
            : Limit(ClientPartition(context), 4, 8));
    }

    internal static string ManagementPartition(HttpContext context)
        => CredentialPartition(context, context.Request.GetBearerToken(), "lum_session_");

    internal static string FeedPartition(HttpContext context)
        => CredentialPartition(context, context.Request.Query["token"].ToString(), "lum_key_");

    internal static string SessionPartition(HttpContext context)
        => HttpContextStudentExtensions.CreateCookieRateLimitIdentity(context.Request.GetEduAuthCookie())
           ?? ClientPartition(context);

    public static string GetBearerToken(this HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "";
    }

    /// <summary>请求是否带有与 Luminous 共用的服务凭据。凭据未配置或过短时一律不通过。</summary>
    public static bool HasValidServiceCredential(this HttpRequest request)
    {
        var expected = request.HttpContext.RequestServices
            .GetRequiredService<ServiceConfiguration>().LuminousInternalToken ?? "";
        return expected.Length >= MinimumServiceTokenLength && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(request.Headers["X-Luminous-Service"].ToString()));
    }

    /// <summary>启动时指出会让用户密钥静默失效的配置。日志不包含任何秘密值。</summary>
    public static void CheckUserKeyConfiguration(this IServiceProvider services, ILogger logger)
    {
        var configuration = services.GetRequiredService<ServiceConfiguration>();
        if ((configuration.LuminousInternalToken?.Length ?? 0) < MinimumServiceTokenLength)
        {
            logger.LogWarning(
                "LUMINOUS_INTERNAL_TOKEN 缺失或少于 {MinimumLength} 个字符，MCP 用户密钥的内部接口会拒绝所有请求",
                MinimumServiceTokenLength);
        }

        if (string.IsNullOrWhiteSpace(configuration.UserKeysDataProtectionPath))
        {
            logger.LogWarning(
                "USER_KEYS_DATA_PROTECTION_PATH 未配置，用户密钥与应用共用密钥环；使用 PostgreSQL 时密钥环与密文在同一个数据库中");
            return;
        }

        try
        {
            // 加密一次会在目录为空时生成密钥环，目录不可写也会在这里暴露，而不是等到用户创建密钥。
            services.GetRequiredKeyedService<IDataProtectionProvider>(UserKeyProtectionProvider.ServiceKey)
                .CreateProtector("startup-check").Protect("startup-check");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "USER_KEYS_DATA_PROTECTION_PATH 指向的目录不可用，用户将无法创建密钥");
        }
    }

    private static string CredentialPartition(HttpContext context, string credential, string prefix)
        => credential.StartsWith(prefix, StringComparison.Ordinal)
            ? $"credential:{UserAccessService.Digest(credential)}"
            : ClientPartition(context);

    private static string ClientPartition(HttpContext context)
        => $"client:{context.Connection.RemoteIpAddress}";

    private static RateLimitPartition<string> Limit(string partition, int permits, int queue)
        => RateLimitPartition.GetConcurrencyLimiter(partition, _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = permits,
            QueueLimit = queue,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
}
