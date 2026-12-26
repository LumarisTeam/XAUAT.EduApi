using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace XAUAT.EduApi.Services;

/// <summary>
/// 用户密钥专用的 Data Protection。配置了 <c>USER_KEYS_DATA_PROTECTION_PATH</c> 时，密钥环单独存放在该目录，
/// 与保存密文的数据库分开；应用全局的密钥环保持原位，只用来解开切换之前写入的密文。
/// 未配置时直接使用全局密钥环。
/// </summary>
public sealed class UserKeyProtectionProvider : IDataProtectionProvider
{
    /// <summary>容器里的服务键：控制器用它与全局的 <see cref="IDataProtectionProvider"/> 区分。</summary>
    public const string ServiceKey = "user-keys";

    private const string ApplicationName = "XAUAT.EduApi.UserKeys";
    private readonly IDataProtectionProvider _shared;
    private readonly IDataProtectionProvider? _dedicated;

    public UserKeyProtectionProvider(IDataProtectionProvider shared, string? dedicatedPath)
    {
        _shared = shared;
        if (!string.IsNullOrWhiteSpace(dedicatedPath))
        {
            _dedicated = DataProtectionProvider.Create(
                new DirectoryInfo(dedicatedPath), builder => builder.SetApplicationName(ApplicationName));
        }
    }

    public IDataProtector CreateProtector(string purpose)
    {
        var shared = _shared.CreateProtector(purpose);
        return _dedicated is null ? shared : new FallbackProtector(_dedicated.CreateProtector(purpose), shared);
    }

    private sealed class FallbackProtector(IDataProtector current, IDataProtector older) : IDataProtector
    {
        public IDataProtector CreateProtector(string purpose)
            => new FallbackProtector(current.CreateProtector(purpose), older.CreateProtector(purpose));

        public byte[] Protect(byte[] plaintext) => current.Protect(plaintext);

        public byte[] Unprotect(byte[] protectedData)
        {
            try
            {
                return current.Unprotect(protectedData);
            }
            catch (CryptographicException)
            {
                return older.Unprotect(protectedData);
            }
        }
    }
}
