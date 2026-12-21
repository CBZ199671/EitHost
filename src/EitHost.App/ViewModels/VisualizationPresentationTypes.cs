namespace EitHost.App.ViewModels;

public sealed record RoiCurveMarker(
    double Left,
    double Top,
    double Size,
    string Tooltip,
    bool Flagged = false)
{
    public bool Missing { get; init; }
    public string Fill => Missing ? "#64748B" : Flagged ? "#DE741C" : "Transparent";
}

public sealed record SelectionOption(string Label, string Value)
{
    public override string ToString()
    {
        return Label;
    }
}
