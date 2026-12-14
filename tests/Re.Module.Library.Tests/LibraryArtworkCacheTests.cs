using System.Net;
using System.Text;
using FluentAssertions;
using Re.Module.Library.Metadata;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Library.Tests;

public sealed class LibraryArtworkCacheTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    [Fact]
    public async Task DownloadStoresAValidatedImageUsingTheSniffedExtension()
    {
        using var root = new TempRoot();
        using var http = new HttpClient(new Reply(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Png)
            {
                Headers = { ContentType = new("application/octet-stream") },
            },
        }));
        var cache = new LibraryArtworkCache(Options(root.Path), http);

        var path = await cache.DownloadAsync(
            "demo", "cover", "https://cdn.example/art.jpg", CancellationToken.None);

        path.Should().EndWith(Path.Combine("demo", "cover.png"));
        (await File.ReadAllBytesAsync(path)).Should().Equal(Png);
    }

    [Fact]
    public async Task DownloadRejectsNonImageMediaAndOversizedDeclaredContent()
    {
        using var root = new TempRoot();
        var html = new HttpClient(new Reply(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html></html>", Encoding.UTF8, "text/html"),
        }));
        var cache = new LibraryArtworkCache(Options(root.Path), html);
        var invalid = () => cache.DownloadAsync(
            "demo", "cover", "https://cdn.example/art", CancellationToken.None);
        (await invalid.Should().ThrowAsync<LibraryArtworkException>())
            .Which.Code.Should().Be(LocalGameErrors.ArtworkInvalid);

        var oversized = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Png),
        };
        oversized.Content.Headers.ContentLength = LibraryArtworkCache.MaxArtworkBytes + 1;
        using var huge = new HttpClient(new Reply(_ => oversized));
        var hugeCache = new LibraryArtworkCache(Options(root.Path), huge);
        var refused = () => hugeCache.DownloadAsync(
            "demo", "cover", "https://cdn.example/art.png", CancellationToken.None);
        (await refused.Should().ThrowAsync<LibraryArtworkException>())
            .Which.Code.Should().Be(LocalGameErrors.ArtworkInvalid);
        Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories)
            .Should().BeEmpty();
    }

    [Fact]
    public async Task DownloadEnforcesTheBodyCapWithoutAContentLength()
    {
        using var root = new TempRoot();
        using var http = new HttpClient(new Reply(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndlessPngStream()),
        }));
        var cache = new LibraryArtworkCache(Options(root.Path), http);

        var download = () => cache.DownloadAsync(
            "demo", "cover", "https://cdn.example/art.png", CancellationToken.None);

        (await download.Should().ThrowAsync<LibraryArtworkException>())
            .Which.Code.Should().Be(LocalGameErrors.ArtworkInvalid);
        Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories)
            .Should().BeEmpty();
    }

    [Fact]
    public async Task DownloadAcceptsAWellFormedSvgWithTheDeclaredImageMediaType()
    {
        using var root = new TempRoot();
        using var http = new HttpClient(new Reply(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>",
                Encoding.UTF8,
                "image/svg+xml"),
        }));
        var cache = new LibraryArtworkCache(Options(root.Path), http);

        var path = await cache.DownloadAsync(
            "demo", "logo", "https://cdn.example/logo", CancellationToken.None);

        path.Should().EndWith(".svg");
        path.Should().StartWith(root.Path);
    }

    private static ModuleOptions Options(string root) => new ModuleOptions(
        false, null, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RL_LIBRARY_ARTWORK"] = root,
        }).WithSettings(["RL_LIBRARY_ARTWORK"]);

    private sealed class Reply(Func<HttpRequestMessage, HttpResponseMessage> route)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(route(request));
    }

    private sealed class EndlessPngStream : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remainingSignature = Math.Max(0, Png.Length - _position);
            var fromSignature = (int)Math.Min(buffer.Length, remainingSignature);
            if (fromSignature > 0)
                Png.AsSpan((int)_position, fromSignature).CopyTo(buffer);
            buffer[fromSignature..].Clear();
            _position += buffer.Length;
            return buffer.Length;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "re-library-artwork-tests",
                Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
