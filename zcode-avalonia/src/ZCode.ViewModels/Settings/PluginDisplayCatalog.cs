using ZCode.Domain.Models;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Provides crisp Lucide icon keys and Simplified Chinese display names / descriptions for
/// official ZCode plugins and first-party Z-Avalonia extensions when upstream metadata only
/// ships English strings or omits icon references.
/// </summary>
public static class PluginDisplayCatalog
{
    private sealed record Entry(string IconKey, string ZhName, string ZhDescription);

    private static readonly Dictionary<string, Entry> BySlug = new(StringComparer.OrdinalIgnoreCase)
    {
        // First-party NativeAOT client extensions
        [ClientPluginIds.SystemMonitor] = new(
            "IconActivity",
            "系统资源监控",
            "顶栏实时 CPU、内存、存储、网络与温度监控"),
        [ClientPluginIds.ContextInsights] = new(
            "IconBarChart",
            "上下文洞察",
            "Token 用量、模型分布与按日趋势洞察"),
        [ClientPluginIds.AutonomousDecision] = new(
            "IconShieldCheck",
            "自主模式决策门控",
            "基于 /v1/decisions 模型的自主模式自动审批与高危拦截"),
        [ClientPluginIds.WebPreviewStudio] = new(
            "IconGlobe",
            "Web 预览增强",
            "控制台报错一键发给 Agent 修复 + 本地 Dev Server 实时预览面板"),

        // Official ZCode plugins
        ["visualize"] = new(
            "IconSparkles",
            "交互可视化",
            "在 ZCode 对话中生成交互式图解、图表与设计预览。"),
        ["android-emulator"] = new(
            "IconSmartphone",
            "Android 模拟器",
            "提供 Android 应用构建、运行检查与模拟器自动化开发工作流。"),
        ["browser-use"] = new(
            "IconGlobe",
            "浏览器自动化",
            "内置浏览器自动化运行时与操作指南，支持网页检查与前端交互验证。"),
        ["browser"] = new(
            "IconGlobe",
            "浏览器工具",
            "控制浏览器打开、检查、点击与验证网页及本地开发页面。"),
        ["documents"] = new(
            "IconFileText",
            "Word 文档",
            "官方 Word（.docx）文档创建、编辑、修订与查看技能套件。"),
        ["document-skills"] = new(
            "IconFileText",
            "文档技能套件",
            "官方 Word / PDF / PPT / Excel 综合文档处理技能集。"),
        ["pdf"] = new(
            "IconFileText",
            "PDF 文档",
            "官方 PDF 文档制作、解析、合并拆分与查看技能套件。"),
        ["presentations"] = new(
            "IconPresentation",
            "演示文稿",
            "官方 PowerPoint（.pptx）演示文稿制作、编辑与查看技能套件。"),
        ["spreadsheets"] = new(
            "IconTable",
            "电子表格",
            "官方 Excel（.xlsx）电子表格制作、公式处理与查看技能套件。"),
        ["image-search"] = new(
            "IconImage",
            "图像搜索",
            "ZCode 官方图像搜索 MCP 服务，用于查找配图与视觉参考素材。"),
        ["ios-simulator"] = new(
            "IconSmartphone",
            "iOS 模拟器",
            "提供 iOS 应用构建、检查与模拟器自动化开发工作流。"),
        ["restore-legacy-sessions"] = new(
            "IconArchive",
            "恢复旧版会话",
            "扫描并恢复旧版 ACP 时代 ZCode 会话记录到新版任务与会话库。"),
        ["plugin-creator"] = new(
            "IconPuzzle",
            "插件创建助手",
            "创建与校验 ZCode 插件，并指导本地市场安装、调试与更新。"),
        ["skill-creator"] = new(
            "IconWrench",
            "技能创建助手",
            "从零编写、编辑并优化 SKILL.md 技能定义，沉淀可复用工作流。"),
        ["zcode-guide"] = new(
            "IconBookOpen",
            "ZCode 使用指南",
            "ZCode 官方使用与自诊断指南，指导配置 MCP、命令、技能与钩子。"),
        ["design"] = new(
            "IconPalette",
            "UI 与原型设计",
            "面向 UI、Web、应用原型与 HTML 演示文稿的工作区设计工作流。"),
        ["zcode-site"] = new(
            "IconGlobe",
            "ZCode 站点部署",
            "一键发布静态项目或临时预览页面至 ZCode Sites，并管理部署站点。"),
        ["superpowers"] = new(
            "IconZap",
            "Superpowers 工作流",
            "工程化开发方法论技能集（头脑风暴、TDD、系统化调试与代码审查）。"),

        // Z-Avalonia-Plugins community starters
        ["z-avalonia-dev-kit"] = new(
            "IconFileCode",
            "Z-Avalonia 开发助手套件",
            ".NET 10 NativeAOT / Avalonia 12 工程规范检查技能、/review-diff、/commit-msg 与只读代码审查子代理。"),
        ["git-hygiene-toolkit"] = new(
            "IconGitBranch",
            "Git 卫生与安全规范套件",
            "安全分支/工作树规范、/release-notes、/clean-branches 与拦截强推/私钥泄露的 PreToolUse 钩子。"),
        ["workspace-notes-mcp"] = new(
            "IconListChecks",
            "项目便签与任务清单 MCP",
            "纯 Node.js 零依赖本地 stdio MCP 服务（读写项目内 .zcode-notes.json）与 /todo 命令。"),
        ["browser-harness-mcp"] = new(
            "IconGlobe",
            "无头浏览器自动化 MCP",
            "零依赖本地 stdio MCP 服务，CDP 驱动真实无头浏览器（或纯 HTTP 静态引擎）做页面快照、点击、输入、控制台捕获与截图，及 /browse 命令。"),
    };

    public static string ResolveIconKey(string? id, string? name, string? category, bool isClientPlugin)
    {
        var key = NormalizeKey(id, name);
        if (key is not null && BySlug.TryGetValue(key, out var entry))
            return entry.IconKey;

        if (isClientPlugin)
            return "IconSparkles";

        var cat = (category ?? string.Empty).Trim().ToLowerInvariant();
        if (cat.Contains("doc", StringComparison.Ordinal) || cat.Contains("pdf", StringComparison.Ordinal))
            return "IconFileText";
        if (cat.Contains("git", StringComparison.Ordinal))
            return "IconGitBranch";
        if (cat.Contains("mcp", StringComparison.Ordinal) || cat.Contains("server", StringComparison.Ordinal))
            return "IconServer";
        if (cat.Contains("design", StringComparison.Ordinal) || cat.Contains("ui", StringComparison.Ordinal))
            return "IconPalette";
        if (cat.Contains("security", StringComparison.Ordinal) || cat.Contains("安全", StringComparison.Ordinal))
            return "IconShieldCheck";

        return "IconPackage";
    }

    public static string ResolveDisplayName(string? id, string? rawName, string? explicitLabel = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitLabel) && ContainsCjk(explicitLabel))
            return explicitLabel.Trim();

        var key = NormalizeKey(id, rawName);
        if (key is not null && BySlug.TryGetValue(key, out var entry))
            return entry.ZhName;

        return !string.IsNullOrWhiteSpace(explicitLabel)
            ? explicitLabel.Trim()
            : (rawName?.Trim() ?? id?.Trim() ?? string.Empty);
    }

    public static string ResolveDescription(string? id, string? rawName, string? rawDescription)
    {
        if (!string.IsNullOrWhiteSpace(rawDescription) && ContainsCjk(rawDescription))
            return rawDescription.Trim();

        var key = NormalizeKey(id, rawName);
        if (key is not null && BySlug.TryGetValue(key, out var entry))
            return entry.ZhDescription;

        return rawDescription?.Trim() ?? string.Empty;
    }

    private static string? NormalizeKey(string? id, string? name)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var trimmedId = id.Trim();
            if (BySlug.ContainsKey(trimmedId)) return trimmedId;
            var at = trimmedId.IndexOf('@');
            if (at > 0)
            {
                var beforeAt = trimmedId[..at].Trim();
                if (BySlug.ContainsKey(beforeAt)) return beforeAt;
            }
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            var trimmedName = name.Trim();
            if (BySlug.ContainsKey(trimmedName)) return trimmedName;
            var at = trimmedName.IndexOf('@');
            if (at > 0)
            {
                var beforeAt = trimmedName[..at].Trim();
                if (BySlug.ContainsKey(beforeAt)) return beforeAt;
            }
        }

        return null;
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch is >= '\u4E00' and <= '\u9FFF')
                return true;
        }
        return false;
    }
}
