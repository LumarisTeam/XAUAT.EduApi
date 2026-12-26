using XAUAT.EduApi.Configuration;

namespace XAUAT.EduApi.Extensions;

/// <summary>
/// 服务配置类
/// 用于封装所有服务配置信息
/// </summary>
public class ServiceConfiguration
{
    /// <summary>
    /// SQL连接字符串
    /// </summary>
    public string? SqlConnectionString { get; set; }

    /// <summary>
    /// Redis连接字符串
    /// </summary>
    public string? RedisConnectionString { get; set; }

    /// <summary>
    /// 是否启用Prometheus监控
    /// </summary>
    public bool EnablePrometheus { get; set; } = true;

    /// <summary>
    /// 是否启用日志
    /// </summary>
    public bool EnableLogging { get; set; } = true;

    /// <summary>
    /// 测试账号配置
    /// </summary>
    public TestAccountOptions TestAccount { get; set; } = new();

    /// <summary>
    /// XAUAT.PaymentAPI 的基础地址（如 http://xauat-paymentapi:8080）。
    /// 支付逻辑已不在 EduApi 内，这是必需的配置项——缺失时启动会直接失败。
    /// </summary>
    public string? PaymentApiBaseUrl { get; set; }

    /// <summary>
    /// 通用统一身份认证接口（<c>/v1/login/unified</c>）允许访问的目标域名，
    /// 逗号分隔，支持 <c>*.域</c> 通配（如 <c>*.example.com</c>）与 <c>*</c>（全部放开）。
    /// <para>
    /// 内置默认 <c>*.edu.cn</c> 且**只能追加、不能覆盖**；留空即只放行教育网域名。
    /// </para>
    /// </summary>
    public string? UnifiedAuthAllowedHosts { get; set; }

    /// <summary>
    /// 用户密钥专用的 Data Protection 密钥环目录。留空则与应用共用密钥环。
    /// </summary>
    public string? UserKeysDataProtectionPath { get; set; }

    /// <summary>
    /// 本服务所属学校在 Luminous 学校表中的代码，写入 MCP 用户密钥，Luminous 据此找到签发密钥的学校。
    /// 签发过密钥后不要修改，否则已有的 MCP 密钥全部失效。
    /// </summary>
    public string SchoolCode { get; set; } = "XAUAT";

    /// <summary>
    /// 与 Luminous 共用的服务凭据，每个学校单独一份，至少 32 个字符。缺失时 <c>/v1/internal/*</c> 拒绝所有请求。
    /// </summary>
    public string? LuminousInternalToken { get; set; }

    /// <summary>
    /// 从环境变量中创建ServiceConfiguration实例
    /// </summary>
    /// <returns>ServiceConfiguration实例</returns>
    public static ServiceConfiguration FromEnvironment()
    {
        return new ServiceConfiguration
        {
            SqlConnectionString = EnvironmentVariableHelper.GetString("SQL"),
            RedisConnectionString = EnvironmentVariableHelper.GetString("REDIS", "Redis"),
            EnablePrometheus = EnvironmentVariableHelper.GetBoolOrDefault(true, "PROMETHEUS_ENABLED", "Prometheus__Enabled"),
            EnableLogging = EnvironmentVariableHelper.GetBoolOrDefault(true, "LOGGING_ENABLED", "Logging__Enabled"),
            TestAccount = EnvironmentVariableHelper.BuildTestAccountOptions(),
            PaymentApiBaseUrl = EnvironmentVariableHelper.GetString("PAYMENT_API_BASE_URL", "PaymentApi__BaseUrl"),
            UnifiedAuthAllowedHosts = EnvironmentVariableHelper.GetString(
                "UNIFIED_AUTH_ALLOWED_HOSTS", "UnifiedAuth__AllowedHosts"),
            UserKeysDataProtectionPath = EnvironmentVariableHelper.GetString("USER_KEYS_DATA_PROTECTION_PATH"),
            SchoolCode = EnvironmentVariableHelper.GetStringOrDefault("XAUAT", "SCHOOL_CODE").Trim().ToUpperInvariant(),
            LuminousInternalToken = EnvironmentVariableHelper.GetString("LUMINOUS_INTERNAL_TOKEN")
        };
    }
}
