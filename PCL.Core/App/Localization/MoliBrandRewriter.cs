using System;

namespace PCL.Core.App.Localization;

/// <summary>
/// 运行时品牌词替换器：在不修改上游语言资源文件的前提下，将界面中的 PCL CE 标识统一替换为 PCL_Moli，
/// 以确保每日同步上游时不会在多语言资源文件上产生合并冲突。
/// </summary>
public static class MoliBrandRewriter
{
    private static readonly string[] _ExcludedPrefixes =
    [
        "Setup.About.Legal.",
        "Setup.About.UpstreamLegal.",
        "Setup.About.Community."
    ];

    public static string Rewrite(string key, string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        foreach (var prefix in _ExcludedPrefixes)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
                return value;
        }

        if (!value.Contains("CE", StringComparison.OrdinalIgnoreCase)
            && !value.Contains("Community Edition", StringComparison.OrdinalIgnoreCase)
            && !value.Contains("社区版", StringComparison.Ordinal))
            return value;

        return value
            .Replace("Plain Craft Launcher Community Edition", "PCL_Moli", StringComparison.Ordinal)
            .Replace("Plain Craft Launcher 社区版", "PCL_Moli", StringComparison.Ordinal)
            .Replace("PCL2-CE", "PCL_Moli", StringComparison.Ordinal)
            .Replace("PCL2 CE", "PCL_Moli", StringComparison.Ordinal)
            .Replace("PCL CE", "PCL_Moli", StringComparison.Ordinal);
    }
}
