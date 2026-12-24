using System.Collections.Generic;
using Rook.Desktop.Sdk;

namespace Rook.Desktop.App.Composition;

/// <summary>Trusted Sharing companion bundled across desktop platforms.</summary>
public static partial class BundledDesktopSurfaces
{
    static partial void RegisterSharing(List<IDesktopSurface> surfaces)
    {
        surfaces.Add(new Re.Module.Sharing.Desktop.SharingDesktop());
    }
}
