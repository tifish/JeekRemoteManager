using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace JeekRemoteManager.Services;

/// <summary>Window colors are independent of both OS brightness and terminal ANSI colors.</summary>
internal sealed record WorkspacePalette(string Code, string StripStart, string StripEnd, string Active,
    WorkspacePalette.Tones Light, WorkspacePalette.Tones Dark)
{
    // The accent used for text and focus needs to be light on dark surfaces.
    // A separate, deeper fill keeps white button labels readable in both modes.
    internal sealed record Tones(string Accent, string Hover, string Pressed, string Tint, string Selection,
        string Edge, string Canvas, string Surface, string Inset, string Input, string? Fill = null)
    {
        public ResourceDictionary Brushes() => new()
        {
            ["AccentBrush"] = Brush(Accent),
            ["AccentHoverBrush"] = Brush(Hover),
            ["AccentPressedBrush"] = Brush(Pressed),
            ["AccentSoftBrush"] = Brush(Tint),
            ["ProtocolBrush"] = Strip(Selection, Tint),
            ["AccentFillBrush"] = Brush(Fill ?? Accent),
            ["AccentForegroundBrush"] = Brush("#FFFFFF"),
            ["SelectedBrush"] = Brush(Selection),
            ["SelectedBorderBrush"] = Brush(Edge),
            ["AppBackgroundBrush"] = Brush(Canvas),
            ["SurfaceBrush"] = Brush(Surface),
            ["SurfaceAltBrush"] = Brush(Inset),
            ["ChromeSurfaceBrush"] = Brush(Inset),
            ["InputBackgroundBrush"] = Brush(Input),
        };
    }

    public static readonly WorkspacePalette[] All =
    [
        new("Ocean", "#0D243E", "#074B69", "#10608D",
            new("#0065BE", "#0057A6", "#004582", "#E3F1FF", "#CDE7FF", "#80B7EB", "#EAF0F7", "#F7FAFE", "#E4ECF5", "#FFFFFF"),
            new("#8DBBFF", "#266ADF", "#174FB7", "#101C31", "#142A49", "#345783",
                "#05070C", "#0B101A", "#070B12", "#101926", Fill: "#2162D4")),
        new("Pine", "#102E2B", "#12544B", "#116958",
            new("#006D53", "#005B44", "#004B39", "#DDF6EC", "#BFE9D9", "#6CB79C", "#EAF2EF", "#F7FBF9", "#DFECE7", "#FFFFFF"),
            new("#80D5B5", "#087F60", "#075942", "#0E241F", "#103329", "#315F50",
                "#040A09", "#091412", "#060E0D", "#0E1E1B", Fill: "#08785A")),
        new("Amber", "#2D2421", "#614025", "#89501C",
            new("#984709", "#813904", "#683005", "#FFF0D7", "#FFDEAD", "#DA9C50", "#F5EFE6", "#FFFAF3", "#F0E7DC", "#FFFFFF"),
            new("#EBC388", "#A15C15", "#7C420C", "#281C11", "#362515", "#705132",
                "#0A0806", "#120F0D", "#0D0B09", "#1C1714", Fill: "#985313")),
        new("Iris", "#191E3F", "#392B73", "#534BA4",
            new("#5741D9", "#4631C4", "#3925A7", "#EEEBFF", "#DDD8FF", "#AEA3F6", "#EFEEF8", "#FAF9FF", "#E9E7F6", "#FFFFFF"),
            new("#B9ACFE", "#7458D9", "#5036AD", "#1D1731", "#2A2047", "#554480",
                "#07060C", "#100D1B", "#0B0912", "#191429", Fill: "#6850CE")),
    ];

    public static WorkspacePalette FromCode(string? code) => All.FirstOrDefault(p => p.Code == code) ?? All[0];

    private static SolidColorBrush Brush(string color) => new(Color.Parse(color));

    private static LinearGradientBrush Strip(string start, string end) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse(start), 0), new GradientStop(Color.Parse(end), 1) },
    };

    private static RadialGradientBrush EditorLight(Tones tones, byte opacity)
    {
        var accent = Color.Parse(tones.Accent);
        return new RadialGradientBrush
        {
            Center = new RelativePoint(0.78, 0, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.78, 0, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.78, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(opacity, accent.R, accent.G, accent.B), 0),
                new GradientStop(Color.FromArgb(0, accent.R, accent.G, accent.B), 1),
            },
        };
    }

    public ResourceDictionary CreateResources()
    {
        var light = Light.Brushes();
        light["EditorCanvasBrush"] = Brush(Light.Canvas);
        light["EditorSectionBrush"] = Brush(Light.Surface);
        light["EditorLightBrush"] = EditorLight(Light, 15);
        light["CommandStripBrush"] = Strip(StripStart, StripEnd);
        light["CommandActiveBrush"] = Brush(Active);
        light["ButtonSurfaceBrush"] = Brush(Light.Input);

        var dark = Dark.Brushes();
        dark["EditorCanvasBrush"] = Brush(Dark.Surface);
        dark["EditorLightBrush"] = EditorLight(Dark, 17);
        dark["CommandStripBrush"] = Strip(Dark.Tint, Dark.Inset);
        dark["CommandActiveBrush"] = Brush(Dark.Selection);
        dark["ButtonSurfaceBrush"] = Brush(Dark.Tint);
        return new ResourceDictionary
        {
            ThemeDictionaries =
            {
                [ThemeVariant.Light] = light,
                [ThemeVariant.Dark] = dark,
            },
        };
    }
}
