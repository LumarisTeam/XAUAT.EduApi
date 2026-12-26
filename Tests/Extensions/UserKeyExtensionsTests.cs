using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XAUAT.EduApi.Extensions;
using XAUAT.EduApi.Services;

namespace XAUAT.EduApi.Tests.Extensions;

public sealed class UserKeyExtensionsTests : IDisposable
{
    private const string Purpose = "user-key-creation-replay-v1";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("eduapi-keyring-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Folder(string name) => Path.Combine(_root.FullName, name);

    /// <summary>走生产同一条注册路径。全局密钥环改到临时目录，避免在测试输出目录生成 ./keys。</summary>
    private ServiceProvider Build(string? dedicatedPath, string? internalToken = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAllServices(new ServiceConfiguration
        {
            PaymentApiBaseUrl = "http://xauat-paymentapi:8080",
            SqlConnectionString = "",
            UserKeysDataProtectionPath = dedicatedPath,
            LuminousInternalToken = internalToken
        });
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Folder("shared")));
        return services.BuildServiceProvider();
    }

    private static IDataProtector UserKeyProtector(IServiceProvider services)
        => services.GetRequiredKeyedService<IDataProtectionProvider>(UserKeyProtectionProvider.ServiceKey).CreateProtector(Purpose);

    private static IDataProtector SharedProtector(IServiceProvider services)
        => services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);

    [Fact]
    public void Should_store_user_key_ring_only_in_configured_directory()
    {
        using var services = Build(Folder("dedicated"));

        var ciphertext = UserKeyProtector(services).Protect("secret");

        Assert.NotEmpty(Directory.GetFiles(Folder("dedicated"), "key-*.xml"));
        Assert.False(Directory.Exists(Folder("shared")));
        Assert.Equal("secret", UserKeyProtector(services).Unprotect(ciphertext));
        Assert.Throws<CryptographicException>(() => SharedProtector(services).Unprotect(ciphertext));
        // 重启后仍能解开。
        using var restarted = Build(Folder("dedicated"));
        Assert.Equal("secret", UserKeyProtector(restarted).Unprotect(ciphertext));
    }

    [Theory]
    [InlineData("")]
    [InlineData("xauat")]
    [InlineData("XAUAT.X")]
    [InlineData("XAUAT\n")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTU")]
    public void Should_refuse_to_start_when_school_code_cannot_be_routed(string code)
    {
        var configuration = new ServiceConfiguration { SchoolCode = code };

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUserKeyServices(configuration));

        Assert.Contains("SCHOOL_CODE", error.Message);
    }

    [Theory]
    [InlineData(null, "XAUAT")]
    [InlineData(" nwpu ", "NWPU")]
    public void Should_read_school_code_from_environment(string? value, string expected)
    {
        var previous = Environment.GetEnvironmentVariable("SCHOOL_CODE");
        try
        {
            Environment.SetEnvironmentVariable("SCHOOL_CODE", value);
            Assert.Equal(expected, ServiceConfiguration.FromEnvironment().SchoolCode);
        }
        finally { Environment.SetEnvironmentVariable("SCHOOL_CODE", previous); }
    }

    [Fact]
    public void Should_not_move_shared_key_ring_when_dedicated_directory_is_configured()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAllServices(new ServiceConfiguration
        {
            PaymentApiBaseUrl = "http://xauat-paymentapi:8080",
            SqlConnectionString = "",
            UserKeysDataProtectionPath = Folder("dedicated")
        });
        using var provider = services.BuildServiceProvider();

        var repository = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository;

        Assert.Equal("keys", Assert.IsType<FileSystemXmlRepository>(repository).Directory.Name);
    }

    [Fact]
    public void Should_read_older_ciphertext_from_shared_ring_when_dedicated_directory_is_added()
    {
        using var services = Build(Folder("dedicated"));
        var older = SharedProtector(services).Protect("older");

        Assert.Equal("older", UserKeyProtector(services).Unprotect(older));
        Assert.Throws<CryptographicException>(() => UserKeyProtector(services).Unprotect("not-a-ciphertext"));
    }

    [Fact]
    public void Should_use_shared_ring_when_directory_is_not_configured()
    {
        using var services = Build(null);

        var ciphertext = UserKeyProtector(services).Protect("secret");

        Assert.Equal("secret", SharedProtector(services).Unprotect(ciphertext));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("too-short")]
    public void Should_warn_at_startup_when_user_key_settings_are_unusable(string? token)
    {
        using var services = Build(null, token);
        var logger = new ListLogger();

        services.CheckUserKeyConfiguration(logger);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("LUMINOUS_INTERNAL_TOKEN"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("USER_KEYS_DATA_PROTECTION_PATH"));
        if (token != null) Assert.DoesNotContain(logger.Entries, e => e.Text.Contains(token));
    }

    [Fact]
    public void Should_not_warn_at_startup_when_user_key_settings_are_valid()
    {
        using var services = Build(Folder("dedicated"), new string('x', 32));
        var logger = new ListLogger();

        services.CheckUserKeyConfiguration(logger);

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void Should_report_key_ring_directory_when_it_cannot_be_written()
    {
        File.WriteAllText(Folder("file"), "");
        using var services = Build(Path.Combine(Folder("file"), "ring"), new string('x', 32));
        var logger = new ListLogger();

        services.CheckUserKeyConfiguration(logger);

        Assert.Equal(LogLevel.Error, Assert.Single(logger.Entries).Level);
    }

    [Fact]
    public void Should_partition_by_credential_digest_and_ignore_forwarded_header()
    {
        static DefaultHttpContext Context(string? bearer = null, string? cookie = null, string? token = null)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
            context.Request.Headers["X-Forwarded-For"] = Guid.NewGuid().ToString();
            if (bearer != null) context.Request.Headers.Authorization = "Bearer " + bearer;
            if (cookie != null) context.Request.Headers["xauat"] = cookie;
            if (token != null) context.Request.QueryString = QueryString.Create("token", token);
            return context;
        }

        var management = UserKeyExtensions.ManagementPartition(Context(bearer: "lum_session_a.secret"));
        Assert.NotEqual(management, UserKeyExtensions.ManagementPartition(Context(bearer: "lum_session_b.secret")));
        var session = UserKeyExtensions.SessionPartition(Context(cookie: "SESSION=a"));
        Assert.NotEqual(session, UserKeyExtensions.SessionPartition(Context(cookie: "SESSION=b")));
        var feed = UserKeyExtensions.FeedPartition(Context(token: "lum_cal_a.secret"));
        Assert.NotEqual(feed, UserKeyExtensions.FeedPartition(Context(token: "lum_cal_b.secret")));

        Assert.DoesNotContain("secret", management + feed);
        Assert.DoesNotContain("SESSION", session);
        Assert.Equal("client:192.0.2.1", UserKeyExtensions.ManagementPartition(Context(bearer: "junk")));
        Assert.Equal("client:192.0.2.1", UserKeyExtensions.SessionPartition(Context()));
        Assert.Equal("client:192.0.2.1", UserKeyExtensions.FeedPartition(Context(token: "junk")));
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
