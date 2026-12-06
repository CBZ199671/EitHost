using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace EitHost.App;

internal sealed class UiFontRecovery(Action<string, Exception> record)
{
    private bool triedBundledFont;
    private bool stopping;

    internal static readonly FontFamily BundledFont = new(
        new Uri("pack://application:,,,/EitHost.App;component/Assets/Fonts/"), "./#Noto Sans CJK SC");

    internal bool TryHandle(Exception error, Action useBundledFont, Action stopAndDrain)
    {
        // Missing a data file must still reach its normal error handler. The December
        // incident originated specifically in DirectWrite while WPF measured glyphs.
        if (error is not FileNotFoundException ||
            error.StackTrace?.Contains("System.Windows.Media.GlyphTypeface.", StringComparison.Ordinal) != true)
            return false;

        if (stopping) return true;
        if (!triedBundledFont)
        {
            triedBundledFont = true;
            record("font-layout", error);
            try
            {
                useBundledFont();
                return true;
            }
            catch (Exception fallbackError) when (!GlobalExceptionDiagnostics.IsFatal(fallbackError))
            {
                record("font-recovery", fallbackError);
            }
        }

        stopping = true;
        record("font-layout-stop", error);
        stopAndDrain();
        return true;
    }

    internal static void UseBundledFont(ResourceDictionary resources)
    {
        VerifyBundledFont();
        foreach (var key in new object[] { "SansFont", "MonoFont", "FigureFont", "SymbolFont",
                     SystemFonts.MessageFontFamilyKey, SystemFonts.MenuFontFamilyKey, SystemFonts.StatusFontFamilyKey,
                     SystemFonts.CaptionFontFamilyKey, SystemFonts.SmallCaptionFontFamilyKey, SystemFonts.IconFontFamilyKey })
            resources[key] = BundledFont;
    }

    internal static void VerifyBundledFont()
    {
        var typeface = new Typeface(BundledFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        if (!typeface.TryGetGlyphTypeface(out var face) ||
            !face.FontUri.ToString().EndsWith("/NotoSansCJKsc-Regular.otf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The bundled workstation font did not resolve to its application resource.");
        var sample = new FormattedText("采集 EIT 0123", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, 14, Brushes.Black, 1);
        if (sample.BuildGeometry(new Point()).Bounds.IsEmpty)
            throw new InvalidDataException("The bundled workstation font could not render the sample.");
    }

    internal static void ApplyTo(Application app)
    {
        UseBundledFont(app.Resources);
        foreach (Window window in app.Windows)
        {
            window.SetResourceReference(Control.FontFamilyProperty, "SansFont");
            window.InvalidateMeasure();
            window.InvalidateVisual();
        }
    }
}
