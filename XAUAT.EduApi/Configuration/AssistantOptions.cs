namespace XAUAT.EduApi.Configuration;

public sealed class AssistantOptions(IConfiguration config)
{
    // ASP.NET Core 将旧环境变量的双下划线转换为冒号。新变量显式置空时也不回退到旧密钥。
    public bool Enabled => IsTrue(config["ASSISTANT_ENABLED"] ?? config["Assistant:Enabled"]);
    public bool Undergraduate => IsTrue(config["ASSISTANT_UNDERGRADUATE"] ?? config["Assistant:Undergraduate"]);
    public bool AllowInternalHttp => IsTrue(config["ASSISTANT_ALLOW_INTERNAL_HTTP"] ?? config["Assistant:AllowInternalHttp"]);
    public string? ChatUrl => config["ASSISTANT_CHAT_URL"] ?? config["Assistant:ChatUrl"];
    public string? ChatKey => config["ASSISTANT_CHAT_KEY"] ?? config["Assistant:ChatKey"];
    public string? CallbackKey => config["ASSISTANT_CALLBACK_KEY"] ?? config["Assistant:CallbackKey"];

    private static bool IsTrue(string? value) => bool.TryParse(value, out var enabled) && enabled;
}
