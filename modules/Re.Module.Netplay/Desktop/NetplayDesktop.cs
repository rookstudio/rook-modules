using Avalonia.Controls;
using Re.Product;
using Rook.Desktop.Sdk;

namespace Re.Module.Netplay.Desktop;

/// <summary>Native presentation of the existing netplay surface. The host owns navigation,
/// review and the visual tree (NetplayView.axaml); this companion owns behavior only.</summary>
public sealed class NetplayDesktop : IDesktopSurface
{
    internal const string SurfaceIdentifier = "netplay.status";

    /// <inheritdoc />
    public string SurfaceId => SurfaceIdentifier;

    /// <inheritdoc />
    public bool CanRender(ModuleSurface surface) =>
        surface.Id == SurfaceIdentifier
        && surface.Version == 1
        && surface.Sections.Any(section => section.Id == "netplay.overview")
        && surface.Sections.Any(section => section.Id == "netplay.games");

    /// <inheritdoc />
    public Control CreateView(DesktopSurfaceContext context) => new NetplayView(context);
}
