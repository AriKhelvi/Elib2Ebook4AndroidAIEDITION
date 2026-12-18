// ============================================================================
// E2E для Android — мост JS → .NET для смены темы системных панелей
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================

#nullable enable

using Microsoft.JSInterop;

namespace E2E.Droid.Services;

public static class ThemeInterop
{
    /// <summary>Вызывается из app.js при каждой смене темы (в том числе когда «как в системе» переключилась вместе с системой).</summary>
    /// <param name="dark">Тёмная тема (тёмная или AMOLED).</param>
    /// <param name="colors">Цвета фона, текста, подсказки и основной кнопки из m3.css.</param>
    [JSInvokable("ApplyNativeTheme")]
    public static void ApplyNativeTheme(bool dark, string[] colors)
    {
        if (colors is not { Length: 5 } || colors.Any(color => color is not { Length: 7 } ||
            color[0] != '#' || !color.Skip(1).All(Uri.IsHexDigit))) return;
        Palette = colors.Select(c => Color.FromArgb(c)).ToArray();
        MauiProgram.Services?.GetService<IPlatformServices>()?.ApplyTheme(dark, colors[0]);
    }

    internal static Color[] Palette { get; private set; } =
        [Color.FromArgb("#F8F9FF"), Color.FromArgb("#191C20"), Color.FromArgb("#43474E"), Color.FromArgb("#0061A4"), Colors.White];

    /// <summary>Повторно читает системную палитру после возвращения из фона: обои могли измениться.</summary>
    [JSInvokable("ReadDynamicPalette")]
    public static object? ReadDynamicPalette()
    {
        var platform = MauiProgram.Services?.GetService<IPlatformServices>();
        return platform?.SupportsDynamicColor == true
            ? new { light = platform.GetDynamicColorScheme(false), dark = platform.GetDynamicColorScheme(true) }
            : null;
    }
}
