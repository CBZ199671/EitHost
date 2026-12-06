using System.Windows.Media;
using EitHost.Core.Reconstruction;

namespace EitHost.App.ViewModels;

internal sealed record ReconstructionComponentImage(Lazy<ImageSource> Bitmap, RealtimeImageColorScaleSnapshot Scale);

internal sealed record ReconstructionComponentImages(
    ReconstructionComponentImage Real, ReconstructionComponentImage Imaginary, bool DefaultImaginary)
{
    internal ReconstructionComponentImage Get(bool imaginary) => imaginary ? Imaginary : Real;
}

public sealed class ReconstructionImageSelection : ObservableObject
{
    private readonly Action<ImageSource> show;
    private ReconstructionComponentImages? frame;
    private int preference = -1;
    private bool expected;
    private bool scalarFrame;

    internal ReconstructionImageSelection(Action<ImageSource> show) => this.show = show;

    public bool Visible => frame is not null || (expected && !scalarFrame);
    public bool Real
    {
        get => !Imaginary;
        set { if (value) Select(false); }
    }
    public bool Imaginary
    {
        get => Visible && WantsImaginary(frame?.DefaultImaginary ?? false);
        set { if (value) Select(true); }
    }

    internal bool WantsImaginary(bool defaultImaginary) => Volatile.Read(ref preference) switch
    {
        0 => false,
        1 => true,
        _ => defaultImaginary
    };

    internal void ExpectComplex(bool value)
    {
        if (expected == value) return;
        var visible = Visible;
        var imaginary = Imaginary;
        expected = value;
        scalarFrame = false;
        NotifySelection(visible, imaginary);
    }

    internal ImageSource? SetFrame(ReconstructionComponentImages? next, bool isScalar = false)
    {
        var visible = Visible;
        var imaginary = Imaginary;
        frame = next;
        scalarFrame = isScalar;
        NotifySelection(visible, imaginary);
        return next?.Get(Imaginary).Bitmap.Value;
    }

    internal void ClearReplay()
    {
        SetFrame(null);
        Volatile.Write(ref preference, -1);
    }

    private void Select(bool imaginary)
    {
        if (!Visible || Imaginary == imaginary) return;
        Volatile.Write(ref preference, imaginary ? 1 : 0);
        if (frame is not null) show(frame.Get(imaginary).Bitmap.Value);
        OnPropertyChanged(nameof(Real));
        OnPropertyChanged(nameof(Imaginary));
    }

    private void NotifySelection(bool previousVisible, bool previousImaginary)
    {
        if (Visible != previousVisible) OnPropertyChanged(nameof(Visible));
        if (Imaginary == previousImaginary) return;
        OnPropertyChanged(nameof(Real));
        OnPropertyChanged(nameof(Imaginary));
    }
}
