namespace Re.Module.Netplay;

/// <summary>The console seam a foreground session uses to publish its code before it blocks. A host
/// or test can replace it through <see cref="Re.Module.Sdk.ModuleServices"/>.</summary>
internal interface INetplayConsole
{
    /// <summary>Writes one line to the user's terminal.</summary>
    void WriteLine(string text);
}

/// <summary>The process console.</summary>
internal sealed class SystemNetplayConsole : INetplayConsole
{
    /// <inheritdoc />
    public void WriteLine(string text) => Console.Out.WriteLine(text);
}
