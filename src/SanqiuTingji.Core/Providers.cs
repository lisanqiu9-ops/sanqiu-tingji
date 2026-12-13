using System.Text.Json.Nodes;

namespace SanqiuTingji;

/// One AI service the user set up: a platform (preset), its OpenAI-compatible base URL and the model
/// to use. The key is not here: it lives in its own DPAPI file (`AIKey`), never in settings.
public sealed class AiProvider
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    /// The preset's id ("ling", "bailian"…), "custom" for anything else.
    public string Preset { get; set; } = "custom";
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";

    // Settings edits this object in place. A retry must keep its original endpoint and model.
    internal AiProvider Snapshot() => (AiProvider)MemberwiseClone();

    // A preset can contain request-builder delegates. Persist only its id, never the computed preset.
    [System.Text.Json.Serialization.JsonIgnore]
    public ProviderPreset Info => ProviderPreset.Find(Preset);
}

/// A platform we know: where its OpenAI-compatible API lives, models worth suggesting, and the few
/// request details that differ (how to turn deep thinking off, how fast requests may start).
/// Suggested models are a starting point; 获取模型列表 asks the platform itself.
public sealed record ProviderPreset(
    string Id,
    string Name,
    string BaseUrl,
    string[] Models,
    string KeyUrl,
    Func<JsonObject>? Extras = null,
    double Spacing = 0.25,
    bool KeyOptional = false,
    string? Hint = null,
    string? DefaultApiPath = null,
    int NotesPromptChars = NotesBatch.MaxPromptChars,
    int NotesMaxTokens = 6000)
{
    /// Ling's gateway answers fact-like prompts with a search essay; its replies are checked for that.
    public bool ChecksHijack => Id == "ling";
    /// Ming's voices (natural speech for speak-back) come with an Ant Ling key only.
    public bool HasMingVoices => Id == "ling";

    /// Accept a server address as well as a full compatible API URL. Explicit paths stay intact.
    public string NormalizeBaseUrl(string value)
    {
        var url = value.Trim().TrimEnd('/');
        if (DefaultApiPath != null && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            return url + DefaultApiPath;
        return url;
    }

    // V4 enables thinking by default. For structured notes request the final JSON directly;
    // do not change legacy model requests or non-DeepSeek compatible endpoints.
    public JsonObject? RequestExtras(string model, bool structured) =>
        Id == "deepseek" && structured && model.StartsWith("deepseek-v4-", StringComparison.OrdinalIgnoreCase)
            ? ThinkingOff() : Extras?.Invoke();

    private static bool IsHighCapacityDeepSeek(string? model) =>
        !string.IsNullOrWhiteSpace(model)
        && (model.StartsWith("deepseek-v4", StringComparison.OrdinalIgnoreCase)
            || model.Equals("deepseek-flash", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith("deepseek-reasoner", StringComparison.OrdinalIgnoreCase));

    /// Per-model single-pass prompt budget for final meeting notes. DeepSeek V4 (1M context) and
    /// Gemini (1M context) handle multi-hour meetings in one pass; 128K+ cloud platforms handle ~2h
    /// meetings in one pass. NotesEngine steps down automatically on HTTP 400/413/422.
    public int ResolveNotesPromptChars(string? model)
    {
        if (Id == "deepseek" && !string.IsNullOrWhiteSpace(model)
            && (model.StartsWith("deepseek-v4", StringComparison.OrdinalIgnoreCase)
                || model.Equals("deepseek-flash", StringComparison.OrdinalIgnoreCase)))
            return MegaPromptChars;
        if (Id == "gemini") return MegaPromptChars;
        return NotesPromptChars;
    }

    /// Fallback max_tokens used ONLY when an unbounded request (no max_tokens field) either hits a
    /// low server default (finish_reason="length") without GET /models metadata, or is rejected by
    /// a legacy gateway that requires max_tokens explicitly.
    public int ResolveFallbackMaxTokens(string? model)
    {
        if (Id == "deepseek" && !string.IsNullOrWhiteSpace(model)
            && (model.StartsWith("deepseek-v4", StringComparison.OrdinalIgnoreCase)
                || model.Equals("deepseek-flash", StringComparison.OrdinalIgnoreCase)))
            return 131072;
        if (Id == "deepseek" && IsHighCapacityDeepSeek(model)) return 65536;
        if (Id == "gemini") return 65536;
        if (NotesPromptChars > NotesBatch.MaxPromptChars) return 32768;
        return 16384;
    }

    private static JsonObject ThinkingOff() => new() { ["thinking"] = new JsonObject { ["type"] = "disabled" } };

    private const int CloudPromptChars = 100000;
    private const int MegaPromptChars = 320000;
    private const int CloudNotesMaxTokens = 8192;
    private const int WideNotesMaxTokens = 16384;
    private const int HighNotesMaxTokens = 32768;

    // Addresses checked against each platform (all answer /models, 401 without a key); models taken
    // from the platforms' current lists (UCloud's aggregated list mirrors the vendors' names).
    // Modern 128K+ cloud platforms read a full ~1h meeting in one pass instead of fragmenting at 24K;
    // NotesEngine steps down automatically if a smaller model returns HTTP 400/413/422.
    public static readonly ProviderPreset[] All =
    [
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", ["deepseek-chat", "deepseek-reasoner"],
            "https://platform.deepseek.com/api_keys",
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: CloudNotesMaxTokens),
        new("bailian", "阿里云百炼（通义千问）", "https://dashscope.aliyuncs.com/compatible-mode/v1",
            ["qwen-plus", "qwen-flash", "qwen-max"],
            "https://bailian.console.aliyun.com/",
            () => new JsonObject { ["enable_thinking"] = false },
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: CloudNotesMaxTokens),
        new("ark", "火山方舟（豆包）", "https://ark.cn-beijing.volces.com/api/v3",
            ["doubao-seed-2-1-lite-260915", "doubao-seed-2-1-turbo-260628", "doubao-seed-2-1-pro-260628"],
            "https://console.volcengine.com/ark", ThinkingOff,
            Hint: "也可以填方舟控制台里以 ep- 开头的接入点 ID",
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: WideNotesMaxTokens),
        new("moonshot", "Kimi（月之暗面）", "https://api.moonshot.cn/v1", ["kimi-k2.5", "moonshot-v1-32k"],
            "https://platform.moonshot.cn/console/api-keys",
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: WideNotesMaxTokens),
        new("zhipu", "智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", ["glm-4.5-air", "glm-4.5"],
            "https://open.bigmodel.cn/usercenter/apikeys", ThinkingOff,
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: WideNotesMaxTokens),
        new("openai", "OpenAI (GPT)", "https://api.openai.com/v1", ["gpt-4.1-mini", "gpt-4.1", "gpt-4o-mini"],
            "https://platform.openai.com/api-keys",
            Hint: "支持 GPT-4.1 / GPT-4o 等官方接口，也可点「拉取列表」更新可用模型",
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: WideNotesMaxTokens),
        new("gemini", "Google Gemini API", "https://generativelanguage.googleapis.com/v1beta/openai",
            ["gemini-2.5-flash", "gemini-2.5-pro"],
            "https://aistudio.google.com/apikey",
            Hint: "使用 Google AI Studio API Key（OpenAI 兼容接口）",
            NotesPromptChars: MegaPromptChars, NotesMaxTokens: HighNotesMaxTokens),
        new("siliconflow", "硅基流动", "https://api.siliconflow.cn/v1", [],
            "https://cloud.siliconflow.cn/account/ak", Hint: "填好 key 后点「拉取列表」"),
        new("ucloud", "UCloud 模型服务（聚合）", "https://api.modelverse.cn/v1",
            ["deepseek-v4.1-flash", "qwen3.7-plus", "glm-5.3-flash", "doubao-seed-2-1-lite-260915"],
            "https://console.ucloud.cn/",
            Hint: "一个 key 可用 DeepSeek、千问、GLM、豆包、Kimi 等多个模型",
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: WideNotesMaxTokens),
        new("minimax", "MiniMax", "https://api.minimaxi.com/v1", ["MiniMax-M3", "MiniMax-M2.7"],
            "https://platform.minimaxi.com/",
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: WideNotesMaxTokens),
        new("hunyuan", "腾讯混元", "https://api.hunyuan.cloud.tencent.com/v1", ["hunyuan-turbos-latest"],
            "https://console.cloud.tencent.com/hunyuan",
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: CloudNotesMaxTokens),
        new("qianfan", "百度千帆（文心）", "https://qianfan.baidubce.com/v2", [],
            "https://console.bce.baidu.com/qianfan/", Hint: "填好 key 后点「拉取列表」"),
        new("ling", "蚂蚁百灵 Ling", "https://api.ant-ling.com/v1", ["Ling-3.1-flash", "Ling-3.0-flash"],
            "https://chat.ant-ling.com/platform/api", ThinkingOff, Spacing: 0.6),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", [], "https://openrouter.ai/keys",
            Hint: "填好 key 后点「拉取列表」",
            NotesPromptChars: CloudPromptChars, NotesMaxTokens: WideNotesMaxTokens),
        new("ollama", "本地 Ollama", "http://localhost:11434/v1", [], "https://ollama.com/download",
            KeyOptional: true, DefaultApiPath: "/v1",
            Hint: "支持本机或局域网 Ollama。填写 http://localhost:11434 自动补全 /v1；点「拉取列表」选已下载模型。"),
        new("custom", "自定义（OpenAI 兼容）", "", [], "",
            Hint: "任何兼容 OpenAI Chat Completions 的服务：填接口地址、Key 和模型名"),
    ];

    public static ProviderPreset Find(string id) => All.FirstOrDefault(p => p.Id == id) ?? All[^1];

    /// A new service set up from this preset, with its first suggested model.
    public AiProvider Create() => new() { Preset = Id, Name = Name, BaseUrl = BaseUrl, Model = Models.FirstOrDefault() ?? "" };
}
