using System.Collections.Generic;
using Rook.Desktop.Sdk;

namespace Rook.Desktop.App.Composition;

/// <summary>Static trusted companion roster supplied by the sibling module repository. This file
/// is compiled into the shell only when the same targets file also adds the companion project.</summary>
public static partial class BundledDesktopSurfaces
{
    static partial void RegisterBundled(List<IDesktopSurface> surfaces)
    {
        surfaces.Add(new Re.Module.Proton.Desktop.ProtonDesktop());
    }
}
