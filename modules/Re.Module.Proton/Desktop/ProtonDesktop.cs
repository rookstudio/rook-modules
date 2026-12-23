using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Media;
using Re.Product;
using Rook.Desktop.Sdk;

namespace Re.Module.Proton.Desktop;

/// <summary>Native presentation of the existing Proton tools route.</summary>
public sealed class ProtonDesktop : IDesktopSurface
{
    private readonly BrowserState _state = new();

    /// <inheritdoc />
    public string SurfaceId => "proton.tools";

    /// <inheritdoc />
    public bool CanRender(ModuleSurface surface) => surface.Id == SurfaceId && surface.Version == 1 &&
        surface.Sections.Any(s => s.Id == "proton.tools") && surface.Sections.Any(s => s.Id == "proton.offers");

    /// <inheritdoc />
    public Control CreateView(DesktopSurfaceContext context) => new ProtonView(context, _state);
}

internal enum Tab { Tools, Updates, Games }

// A fresh snapshot replaces the view after maintenance. Keep navigation, not obsolete offers or callbacks.
internal sealed class BrowserState
{
    internal bool? Rook;
    internal Tab Tab;
    internal string Query = "";
    internal string? Channel;
    internal bool InstalledOnly;
    internal string? ToolId;
    internal readonly HashSet<string> Expanded = new(StringComparer.Ordinal);
}

internal sealed record Project(string Name, string Description, string? Repository, IBrush Ink)
{
    // Links are owned by this presentation. Never launch download URLs or paths from the daemon.
    internal static Project For(string provider) => provider switch
    {
        "proton-ge" => new("GE-Proton", "Community Proton builds with additional media support and game-specific fixes.",
            "https://github.com/GloriousEggroll/proton-ge-custom", Brushes.MediumPurple),
        "proton-cachyos" => new("Proton-CachyOS", "CachyOS builds with performance patches, in stable and preview channels.",
            "https://github.com/CachyOS/proton-cachyos", Brushes.LightSeaGreen),
        "dw-proton" => new("DW-Proton", "Dawn Winery’s Proton fork with compatibility fixes for specific games.",
            "https://github.com/dawn-winery/dwproton-mirror", Brushes.CornflowerBlue),
        "proton-rtsp" => new("Proton-RTSP", "A Proton build with support for RTSP video streams.",
            "https://github.com/SpookySkeletons/proton-rtsp", Brushes.DarkOrange),
        "proton-wineland" => new("Proton-Wineland", "Wayland-focused Proton builds with patches for Windows applications and launchers.",
            "https://github.com/nanomatters/proton-salkim", Brushes.IndianRed),
        "luxtorpeda" => new("Luxtorpeda", "Runs supported games with native Linux engines instead of translating Windows calls.",
            "https://codeberg.org/luxtorpeda/luxtorpeda", Brushes.Orchid),
        "proton-em" => new("Proton-EM", "A custom Proton build with additional display and HDR patches.",
            "https://github.com/BananaWorks07/Proton", Brushes.MediumSeaGreen),
        "wine" => new("Wine", "Kron4ek’s Wine builds for running Windows software with local Rook profiles.",
            "https://github.com/Kron4ek/Wine-Builds", Brushes.IndianRed),
        "valve" => new("Valve Proton", "Official compatibility tools. Steam manages their updates and removal.",
            "https://github.com/ValveSoftware/Proton", Brushes.SteelBlue),
        "custom" => new("Other tools", "Locally discovered tools. Manage these with their original installer.", null, Brushes.SlateGray),
        _ => new(provider, "Compatibility tools from the configured catalog.", null, Brushes.SlateGray),
    };
}

internal sealed class BuildRow(SurfaceItem item, Project project, int users)
{
    public SurfaceItem Item => item;
    public string Title => item.Title;
    public bool Installed => item.Package?.Installed != false;
    public bool CanInstall => item.Package is { Installed: false, Compatible: true };
    public bool CanRemove => item.Package is { Installed: true, CanRemove: true } && users == 0;
    public bool Incompatible => item.Package is { Installed: false, Compatible: false };
    public bool Used => users != 0;
    public string Usage => users == 1 ? "1 game" : $"{users} games";
    public string Action => IsUpdate ? "Update" : "Install";
    public bool IsUpdate => CanInstall && item.Package?.UpdateFrom is not null;
    public string ActionLabel => $"{Action} {Title} for {item.Package?.Target}";
    public string RemoveLabel => $"Remove {Title} from {item.Package?.Target}";
    public string? Notes => project.Repository is { } repo && item.Package?.ReleaseTag is { Length: > 0 } tag
        ? $"{repo}/releases/tag/{Uri.EscapeDataString(tag)}" : null;
    public bool HasNotes => project.Repository != null && item.Package?.ReleaseTag is { Length: > 0 };
    public string? Detail => item.Package is not { Installed: false } p ? item.Subtitle :
        (IsUpdate ? $"From {p.UpdateFrom}  ·  " : "") + $"{ChannelName(p.Channel)}  ·  {p.Architecture}  ·  {p.Bytes / 1048576d:0.#} MiB";
    internal static string ChannelName(string value) => value switch
    {
        "stable" => "Stable", "preview" => "Preview", "legacy" => "Legacy", _ => value,
    };
}

internal sealed class ToolFamily : INotifyPropertyChanged
{
    private readonly BuildRow[] _builds;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Provider { get; }
    public Project Project { get; }
    public bool HasLinks => Project.Repository != null;
    public string? Releases => HasLinks ? Project.Repository + (Provider == "valve" ? "/wiki/Changelog" : "/releases") : null;
    public string Summary { get; }
    public string Count { get; }
    public bool HasUpdate { get; }
    public bool Expanded { get; private set; }
    public BuildRow[]? VisibleBuilds => Expanded ? _builds : null;

    internal ToolFamily(string provider, Project project, BuildRow[] builds, bool expanded)
    {
        Provider = provider;
        Project = project;
        _builds = builds;
        Expanded = expanded;
        var installed = builds.Count(b => b.Installed);
        HasUpdate = builds.Any(b => b.IsUpdate);
        Count = builds.Length == 1 ? "1 build" : $"{builds.Length} builds";
        Summary = installed == 0 ? (builds.FirstOrDefault(b => b.CanInstall) ?? builds[0]).Title :
            installed == 1 ? $"Installed  ·  {builds[0].Title}" :
            $"{installed} installed  ·  {builds[0].Title}";
    }

    internal void Toggle()
    {
        Expanded = !Expanded;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Expanded)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(VisibleBuilds)));
    }
}
