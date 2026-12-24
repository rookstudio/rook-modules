using System.Collections.Generic;
using Rook.Desktop.Sdk;

namespace Rook.Desktop.App.Composition;

/// <summary>Trusted official Netplay companion; mounted only when its backend surface is live.</summary>
public static partial class BundledDesktopSurfaces
{
    static partial void RegisterNetplay(List<IDesktopSurface> surfaces)
    {
        surfaces.Add(new Re.Module.Netplay.Desktop.NetplayDesktop());
    }
}
