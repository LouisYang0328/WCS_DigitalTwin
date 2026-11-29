namespace WcsGateway.Modeling;

/// <summary>
/// 国内主流 OpenAI 兼容服务商目录（唯一来源，经 GET /api/ai/vendors 下发）。
/// 只作为表单默认值与下拉候选：选中后填充网址/模型/能力开关，用户仍可手动输入其他型号。
/// 模型名随厂商版本演进，一律以各服务商控制台的模型列表为准，这里给的是接入入口与常用推荐项。
/// </summary>
public sealed record AiVendor(string Id, string Label, string Endpoint, string Model,
    string VisionModel, bool SupportsVision, bool SupportsJsonMode,
    string[] Models, string[] VisionModels, string Note);

public static class AiVendors
{
    public static readonly IReadOnlyList<AiVendor> All =
    [
        new("deepseek", "DeepSeek（深度求索）",
            "https://api.deepseek.com/chat/completions",
            "deepseek-flash", "", true, true,
            ["deepseek-flash", "deepseek-v4-pro"],
            ["deepseek-flash"],
            "deepseek-flash 支持图像理解；deepseek-v4-pro 为纯文本推理，看照片请把视觉模型选 deepseek-flash。已下线的 deepseek-chat / deepseek-reasoner 不要再用。"),
        new("qwen", "通义千问（阿里云百炼）",
            "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions",
            "qwen3-vl-plus", "", true, true,
            ["qwen3-vl-plus", "qwen-vl-max", "qwen3.8-max", "qwen-plus"],
            ["qwen3-vl-plus", "qwen-vl-max"],
            "走 OpenAI 兼容模式（Base URL 为 …/compatible-mode/v1）；看现场照片请选 qwen-vl / qwen3-vl 视觉型号。"),
        new("zhipu", "智谱 GLM（Z.AI）",
            "https://open.bigmodel.cn/api/paas/v4/chat/completions",
            "glm-4.7-flash", "glm-4.6v-flash", true, true,
            ["glm-4.7-flash", "glm-5.3", "glm-4.6v-flash"],
            ["glm-4.6v-flash", "glm-4.1v-thinking-flash", "glm-4v-flash"],
            "文本与视觉共用同一端点；看图请把视觉模型设为带 V 的型号（如 glm-4.6v-flash）。"),
        new("kimi", "Kimi（月之暗面 Moonshot）",
            "https://api.moonshot.cn/v1/chat/completions",
            "kimi-k3.1-pro", "", true, true,
            ["kimi-k3.1-pro", "kimi-k3", "kimi-k2.6"],
            ["kimi-k3.1-pro", "kimi-k3", "kimi-k2.6"],
            "kimi-k3 系列原生支持图片理解，图片以 base64 data URL 传入即可。"),
        new("volcengine", "火山方舟（豆包 Doubao）",
            "https://ark.cn-beijing.volces.com/api/v3/chat/completions",
            "doubao-seed-2-1-pro-260915", "", true, true,
            ["doubao-seed-2-1-pro-260915", "doubao-seed-2.1-pro", "doubao-seed-2.1-lite"],
            [],
            "Model 填模型 ID 或推理接入点 ep-xxxxxxxx；视觉型号请按方舟模型列表手动输入，选「手动输入…」填写。"),
        new("hunyuan", "腾讯混元",
            "https://api.hunyuan.cloud.tencent.com/v1/chat/completions",
            "hunyuan-turbos-latest", "hunyuan-vision-latest", true, true,
            ["hunyuan-turbos-latest", "hunyuan-lite", "hunyuan-t1-latest"],
            ["hunyuan-vision-latest"],
            "需使用 TokenHub 的 OpenAI 兼容 API Key（不是 CAM SecretId/SecretKey）；看图请选 hunyuan-vision 系列。"),
        new("custom", "自定义（其他 OpenAI 兼容服务）",
            "", "", "", true, true,
            [], [],
            "本地 vLLM / Ollama / 聚合网关等：填自己的 …/v1/chat/completions；不支持图片时关闭「支持图片输入」，不支持 response_format 时关闭「支持 JSON 模式」。")
    ];
}
