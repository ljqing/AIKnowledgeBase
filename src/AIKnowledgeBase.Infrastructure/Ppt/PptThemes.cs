namespace AIKnowledgeBase.Infrastructure.Ppt;

/// <summary>一套演示文稿配色。所有颜色为 6 位十六进制（不含 #）。</summary>
public sealed record PptThemePalette(
    string Id,
    string BackgroundHex,
    string SurfaceHex,
    string PrimaryHex,
    string PrimarySoftHex,
    string AccentHex,
    string TextHex,
    string MutedHex,
    string OnPrimaryHex,
    string OnPrimaryMutedHex);

/// <summary>内置视觉主题。</summary>
public static class PptThemes
{
    public const string Business = "business";
    public const string Minimal = "minimal";
    public const string Warm = "warm";

    private static readonly PptThemePalette BusinessPalette = new(
        Business,
        BackgroundHex: "FFFFFF",
        SurfaceHex: "EEF4FB",
        PrimaryHex: "0F2B46",
        PrimarySoftHex: "1A4067",
        AccentHex: "2E7BE6",
        TextHex: "1F2329",
        MutedHex: "5E6C7B",
        OnPrimaryHex: "FFFFFF",
        OnPrimaryMutedHex: "B8CDE5");

    private static readonly PptThemePalette MinimalPalette = new(
        Minimal,
        BackgroundHex: "FFFFFF",
        SurfaceHex: "F2F3F5",
        PrimaryHex: "161A1F",
        PrimarySoftHex: "2A3038",
        AccentHex: "4B5563",
        TextHex: "1F2329",
        MutedHex: "6B7280",
        OnPrimaryHex: "FFFFFF",
        OnPrimaryMutedHex: "B8BEC7");

    private static readonly PptThemePalette WarmPalette = new(
        Warm,
        BackgroundHex: "FFFBF5",
        SurfaceHex: "FBEEDF",
        PrimaryHex: "5B2E1A",
        PrimarySoftHex: "7A4228",
        AccentHex: "D96B27",
        TextHex: "33241B",
        MutedHex: "7A6252",
        OnPrimaryHex: "FFF9F2",
        OnPrimaryMutedHex: "F0D9C6");

    private static readonly IReadOnlyDictionary<string, PptThemePalette> Map =
        new Dictionary<string, PptThemePalette>(StringComparer.OrdinalIgnoreCase)
        {
            [Business] = BusinessPalette,
            [Minimal] = MinimalPalette,
            [Warm] = WarmPalette
        };

    public static IReadOnlyList<string> All { get; } = new[] { Business, Minimal, Warm };

    public static bool Contains(string? id) =>
        !string.IsNullOrWhiteSpace(id) && Map.ContainsKey(id.Trim());

    public static PptThemePalette Resolve(string? id) =>
        !string.IsNullOrWhiteSpace(id) && Map.TryGetValue(id.Trim(), out var palette)
            ? palette
            : BusinessPalette;
}
