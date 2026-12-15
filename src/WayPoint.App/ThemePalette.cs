namespace WayPoint.App;

/// <summary>Central theme accent values with foreground contrast suitable for small UI labels.</summary>
internal static class ThemePalette
{
    public static string GetTextHex(bool lightTheme) => lightTheme ? "#FF18263A" : "#FFF3F7FC";

    public static string GetMutedTextHex(bool lightTheme) => lightTheme ? "#FF586B84" : "#FFA9B8CC";

    public static string GetAccentHex(string? accent, bool lightTheme) => accent switch
    {
        "Blue" => lightTheme ? "#FF1B4FAD" : "#FF94BCFF",
        "Violet" => lightTheme ? "#FF6042B4" : "#FFC0B4FF",
        "Emerald" => lightTheme ? "#FF096346" : "#FF71E0BD",
        _ => lightTheme ? "#FF075782" : "#FF48D2F5"
    };
}
