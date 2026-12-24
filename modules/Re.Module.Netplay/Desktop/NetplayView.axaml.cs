using Avalonia.Controls;
using Avalonia.Input.Platform;
using Rook.Desktop.Sdk;

namespace Re.Module.Netplay.Desktop;

/// <summary>Behavior for the parent-authored NetplayView.axaml. The view receives the scoped
/// surface context and binds only to <see cref="NetplayViewModel"/>; layout and visuals belong to
/// the host's XAML.</summary>
internal sealed partial class NetplayView : UserControl, IDisposable
{
    private NetplayViewModel? _viewModel;

    /// <summary>Parameterless constructor required by the Avalonia XAML loader.</summary>
    public NetplayView()
    {
        InitializeComponent();
    }

    /// <summary>Creates the view for one live surface snapshot.</summary>
    public NetplayView(DesktopSurfaceContext context) : this()
    {
        ArgumentNullException.ThrowIfNull(context);
        _viewModel = new NetplayViewModel(context, CopyToClipboardAsync);
        DataContext = _viewModel;
        _ = _viewModel.InitializeAsync();
    }

    /// <inheritdoc />
    public void Dispose() => _viewModel?.Dispose();

    private async Task CopyToClipboardAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
            ?? throw new InvalidOperationException("The clipboard is unavailable.");
        await clipboard.SetTextAsync(text).ConfigureAwait(true);
    }
}
