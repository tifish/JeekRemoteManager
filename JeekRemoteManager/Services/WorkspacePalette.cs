using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace JeekRemoteManager.Services;

/// <summary>Window colors are independent of both OS brightness and terminal ANSI colors.</summary>
internal sealed record WorkspacePalette(string Code, string StripStart, string StripEnd, string Active,
    WorkspacePalette.Tones Light, WorkspacePalette.Tones Dark)
{
    internal sealed record Tones(string Accent, string Hover, string Pressed, string Tint, string Selection,
        string Edge, string Canvas, string Surface, string Inset, string Input)
    {
        public ResourceDictionary Brushes(bool dark) => new()
        {
            ["AccentBrush"] = Brush(Accent),
            ["AccentHoverBrush"] = Brush(Hover),
            ["AccentPressedBrush"] = Brush(Pressed),
            ["AccentSoftBrush"] = Brush(Tint),
            ["AccentForegroundBrush"] = Brush(dark ? "#0D1B24" : "#FFFFFF"),
            ["SelectedBrush"] = Brush(Selection),
            ["SelectedBorderBrush"] = Brush(Edge),
            ["AppBackgroundBrush"] = Brush(Canvas),
            ["SurfaceBrush"] = Brush(Surface),
            ["SurfaceAltBrush"] = Brush(Inset),
            ["ChromeSurfaceBrush"] = Brush(Inset),
            ["InputBackgroundBrush"] = Brush(Input),
            ["FloatingActionBrush"] = Brush(Accent),
        };
    }

    public static readonly WorkspacePalette[] All =
    [
        new("Ocean", "#0D243E", "#074B69", "#10608D",
            new("#0065BE", "#0057A6", "#004582", "#E3F1FF", "#D9ECFF", "#80B7EB", "#EDF2F8", "#FFFFFF", "#F5F8FC", "#FBFDFF"),
            new("#74C5FF", "#99D6FF", "#53B3F3", "#163A57", "#153F60", "#468DBF", "#0C141F", "#192634", "#121E2B", "#0F1925")),
        new("Pine", "#102E2B", "#12544B", "#116958",
            new("#006D53", "#005B44", "#004B39", "#DDF6EC", "#D2F0E5", "#6CB79C", "#EBF2EF", "#FFFFFF", "#F3F8F5", "#FBFDFC"),
            new("#5EE3B7", "#8EF5CE", "#3DC79A", "#123F36", "#16463C", "#489C82", "#0C1817", "#192C2A", "#112220", "#0F1C1B")),
        new("Amber", "#2D2421", "#614025", "#89501C",
            new("#984709", "#813904", "#683005", "#FFF0D7", "#FFE8C3", "#DA9C50", "#F4EFE8", "#FFFDF9", "#FAF6EF", "#FFFCF6"),
            new("#FFC166", "#FFD490", "#EFA649", "#49331E", "#50381D", "#B58442", "#1A1714", "#302923", "#241F1B", "#1D1916")),
        new("Iris", "#191E3F", "#392B73", "#534BA4",
            new("#5741D9", "#4631C4", "#3925A7", "#EEEBFF", "#E7E5FF", "#AEA3F6", "#EEF0F8", "#FFFFFF", "#F5F6FD", "#FBFCFF"),
            new("#B5AAFF", "#CAC2FF", "#9E91FA", "#353064", "#3A356B", "#8E83E3", "#101122", "#20233C", "#191C32", "#15182C")),
    ];

    public static WorkspacePalette FromCode(string? code) => All.FirstOrDefault(p => p.Code == code) ?? All[0];

    private static SolidColorBrush Brush(string color) => new(Color.Parse(color));

    public LinearGradientBrush CommandStrip() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse(StripStart), 0), new GradientStop(Color.Parse(StripEnd), 1) },
    };

    public ResourceDictionary CreateResources() => new()
    {
        ["CommandStripBrush"] = CommandStrip(),
        ["CommandActiveBrush"] = Brush(Active),
        ["BrandBrush"] = Brush(Light.Accent),
        ThemeDictionaries =
        {
            [ThemeVariant.Light] = Light.Brushes(false),
            [ThemeVariant.Dark] = Dark.Brushes(true),
        },
    };
}
