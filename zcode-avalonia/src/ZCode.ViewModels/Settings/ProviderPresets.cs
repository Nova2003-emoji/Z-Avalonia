namespace ZCode.ViewModels.Settings;

/// <summary>
/// A curated "common provider" preset: name + Base URL + API format + a short description.
/// Presets never carry secrets; they only prefill the provider editor.
/// </summary>
public sealed record ProviderPreset(string Id, string Name, string BaseUrl, string ApiType, string Hint);

/// <summary>Well-known OpenAI-compatible / Anthropic-compatible provider endpoints.</summary>
public static class ProviderPresetCatalog
{
    public static IReadOnlyList<ProviderPreset> All { get; } =
    [
        new("openai", "OpenAI", "https://api.openai.com/v1", "openai-responses", "OpenAI 官方 Responses API"),
        new("anthropic", "Anthropic", "https://api.anthropic.com", "anthropic-messages", "Claude 官方 Messages API"),
        new("deepseek", "DeepSeek", "https://api.deepseek.com", "openai-chat-completions", "DeepSeek 官方 API"),
        new("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "openai-chat-completions", "Gemini OpenAI 兼容端点"),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", "openai-chat-completions", "多模型聚合路由"),
        new("bigmodel", "智谱 BigModel", "https://open.bigmodel.cn/api/paas/v4", "openai-chat-completions", "智谱开放平台 GLM"),
        new("zai", "Z.AI", "https://api.z.ai/api/paas/v4", "openai-chat-completions", "Z.AI 国际端点"),
        new("siliconflow", "硅基流动", "https://api.siliconflow.cn/v1", "openai-chat-completions", "SiliconFlow 国内端点"),
        new("dashscope", "阿里云百炼", "https://dashscope.aliyuncs.com/compatible-mode/v1", "openai-chat-completions", "DashScope / Qwen"),
        new("volcengine", "火山方舟", "https://ark.cn-beijing.volces.com/api/v3", "openai-chat-completions", "Volcengine Ark / 豆包"),
        new("moonshot", "Moonshot (Kimi)", "https://api.moonshot.cn/v1", "openai-chat-completions", "月之暗面国内端点"),
        new("minimax", "MiniMax", "https://api.minimax.cn/anthropic/v1", "anthropic-messages", "MiniMax Anthropic 兼容端点"),
        new("xai", "xAI (Grok)", "https://api.x.ai/v1", "openai-chat-completions", "xAI 官方端点"),
        new("ollama", "Ollama (本地)", "http://localhost:11434/v1", "openai-chat-completions", "本机 Ollama 服务（无需密钥）"),
    ];
}
