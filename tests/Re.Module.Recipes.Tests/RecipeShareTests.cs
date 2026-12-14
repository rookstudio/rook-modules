using Re.Module.Thunderstore;
using FluentAssertions;
using Re.GameFamilies.Loaders;
using Re.Module.Recipes;
using Re.Module.Sdk;
using Re.Platform.Local;
using Re.Product.Sharing;

namespace Re.Module.Recipes.Tests;

public sealed class RecipeShareTests
{
    private const string Profile = "shared";
    private const string Imported = "imported";

    [Fact]
    public async Task CapturePreviewAndFingerprintDescribeOneProfileWithoutWriting()
    {
        using var fixture = Fixture.Create();
        var profiles = fixture.Profiles;
        profiles.Save(new ProfileDocument(
        [
            new InstalledPackage(
                "Team", "Mod", "1.2.3", [], true,
                [new ManagedFile("BepInEx/plugins/Mod.dll", new string('a', 64))]),
            new InstalledPackage("Team", "Lib", "0.9.0", [], false, []),
        ])
        { Name = Profile });
        var share = fixture.Share();
        share.Should().BeAssignableTo<IShareGamePayloadContract>()
            .Which.PayloadContract.NormalizedReferences.Should().BeFalse();
        share.Should().BeAssignableTo<IShareGamePayloadContract>()
            .Which.PayloadContract.AcceptedGap.Should().Contain("game-owned");

        var capture = await share.CaptureAsync(new ShareCaptureRequest(
            fixture.Target(Profile), "Shared", null, null, IncludeUserFiles: false));

        capture.Payload.Kind.Should().Be(RecipeShareGame.PayloadKind);
        var manifest = capture.Manifest!;
        manifest.Policy.Should().Be("exact");
        manifest.Entries.Should().HaveCount(2);
        manifest.Entries.Should().OnlyContain(entry =>
            entry.Provider == "thunderstore"
            && entry.Kind == ShareContentKinds.Mod
            && entry.Required
            && entry.FileId == entry.Version);
        manifest.Entries.Single(entry => entry.Id == "Team/Mod").Version.Should().Be("1.2.3");
        capture.Attachments.Should().BeEmpty();
        capture.Sources.Select(source => source.Prefix).Should().Equal(
            "https://thunderstore.io",
            "https://ccdn.thunderstore.io",
            "https://gcdn.thunderstore.io");

        var document = Document(capture, fixture.Pack, Profile);

        var preview = await share.PreviewAsync(new SharePreviewRequest(
            document, $"{fixture.Pack.Id}/{Imported}", Replace: false));

        preview.CanApply.Should().BeTrue();
        preview.Conflicts.Should().BeEmpty();
        preview.Files.Select(row => row.Change).Should().Equal(
            ShareFileChanges.Add, ShareFileChanges.Add);
        preview.Files.Select(row => row.Id).Should().BeEquivalentTo(["Team/Mod", "Team/Lib"]);
        Directory.Exists(fixture.Layout.ProfileRoot(Imported)).Should().BeFalse(
            "a preview never writes");

        var fingerprint = await share.FingerprintAsync($"{fixture.Pack.Id}/{Profile}");
        fingerprint.Should().NotBeNull();
        fingerprint.Should().Be(await share.FingerprintAsync($"{fixture.Pack.Id}/{Profile}"));
        (await share.FingerprintAsync($"{fixture.Pack.Id}/absent")).Should().BeNull();
    }

    [Fact]
    public async Task ConfigAttachmentRoundTripsThroughApplyWithoutNetwork()
    {
        using var fixture = Fixture.Create();
        fixture.Profiles.Save(new ProfileDocument([]) { Name = Profile });
        var config = Path.Combine(
            fixture.Layout.ProfileRoot(Profile), "BepInEx", "config", "shared.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        const string contents = "[Main]\nValue=1\n";
        File.WriteAllText(config, contents);
        var share = fixture.Share();

        var capture = await share.CaptureAsync(new ShareCaptureRequest(
            fixture.Target(Profile), "Shared", null, null, IncludeUserFiles: true));

        capture.Attachments.Should().ContainSingle();
        var attachment = capture.Attachments[0];
        attachment.Path.Should().Be("BepInEx/config/shared.cfg");
        attachment.Size.Should().Be(new FileInfo(config).Length);
        capture.ApproximateBytes.Should().Be(attachment.Size);

        var document = Document(capture, fixture.Pack, Profile);
        var result = await share.ApplyAsync(new ShareApplyRequest(
            document,
            $"{fixture.Pack.Id}/{Imported}",
            AllowNetwork: false,
            AllowWrite: true,
            AllowUserData: true,
            Replace: false,
            Force: false,
            LocalTargetName: null));

        result.Succeeded.Should().BeTrue(result.Detail);
        result.LocalTargetId.Should().Be($"{fixture.Pack.Id}/{Imported}");
        var applied = Path.Combine(
            fixture.Layout.ProfileRoot(Imported), "BepInEx", "config", "shared.cfg");
        File.Exists(applied).Should().BeTrue();
        File.ReadAllText(applied).Should().Be(contents);
        fixture.Profiles.Read(Imported).Packages.Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyRefusesWithoutWriteNetworkOrUserDataConsent()
    {
        using var fixture = Fixture.Create();
        fixture.Profiles.Save(new ProfileDocument(
        [
            new InstalledPackage("Team", "Mod", "1.2.3", [], true, []),
        ])
        { Name = Profile });
        var config = Path.Combine(
            fixture.Layout.ProfileRoot(Profile), "BepInEx", "config", "shared.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, "value");
        var share = fixture.Share();
        var capture = await share.CaptureAsync(new ShareCaptureRequest(
            fixture.Target(Profile), "Shared", null, null, IncludeUserFiles: true));
        var document = Document(capture, fixture.Pack, Profile);

        var noWrite = () => share.ApplyAsync(new ShareApplyRequest(
            document, null, AllowNetwork: true, AllowWrite: false,
            AllowUserData: true, Replace: false, Force: false, LocalTargetName: null));
        (await noWrite.Should().ThrowAsync<ShareException>())
            .Which.Code.Should().Be(ShareCodes.WriteNotAllowed);

        var noNetwork = () => share.ApplyAsync(new ShareApplyRequest(
            document, null, AllowNetwork: false, AllowWrite: true,
            AllowUserData: true, Replace: false, Force: false, LocalTargetName: null));
        (await noNetwork.Should().ThrowAsync<ShareException>())
            .Which.Code.Should().Be(ShareCodes.SourcesNotAllowed);

        var noUserData = () => share.ApplyAsync(new ShareApplyRequest(
            document, null, AllowNetwork: true, AllowWrite: true,
            AllowUserData: false, Replace: false, Force: false, LocalTargetName: null));
        (await noUserData.Should().ThrowAsync<ShareException>())
            .Which.Code.Should().Be(ShareCodes.WriteNotAllowed);

        Directory.Exists(fixture.Layout.ProfileRoot(Imported)).Should().BeFalse();
    }

    [Fact]
    public async Task InvalidAttachmentsAreRejectedBeforeAnyProfileWrite()
    {
        using var fixture = Fixture.Create();
        fixture.Profiles.Save(new ProfileDocument([]) { Name = Profile });
        var share = fixture.Share();
        var capture = await share.CaptureAsync(new ShareCaptureRequest(
            fixture.Target(Profile), "Shared", null, null, IncludeUserFiles: false));
        var baseDocument = Document(capture, fixture.Pack, Profile);
        var digest = new string('0', 64);
        var cases = new ShareAttachment[]
        {
            new("BepInEx/config/bad.cfg", digest, 3, "not-base64"),
            new("BepInEx/config/bad.cfg", digest, 3, "AQID"),
            new("BepInEx/config/bad.cfg", new string('0', 64), 2, "AQID"),
            new("plugins/bad.dll", digest, 3, "AQID"),
        };
        for (var index = 0; index < cases.Length; index++)
        {
            var target = "invalid-" + index;
            var document = baseDocument with { Attachments = [cases[index]] };
            var error = await Assert.ThrowsAsync<ShareException>(() =>
                share.ApplyAsync(new ShareApplyRequest(
                    document,
                    $"{fixture.Pack.Id}/{target}",
                    AllowNetwork: false,
                    AllowWrite: true,
                    AllowUserData: true,
                    Replace: false,
                    Force: false,
                    LocalTargetName: null)));
            error.Code.Should().Be(ShareCodes.InvalidProfile);
            Directory.Exists(fixture.Layout.ProfileRoot(target)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task PackWithoutLocalContentClaimsNoTargetsAndRefusesCapture()
    {
        using var fixture = Fixture.Create();
        var share = fixture.Share();

        (await share.ListTargetsAsync()).Should().BeEmpty();

        var capture = () => share.CaptureAsync(new ShareCaptureRequest(
            fixture.Target(Profile), "Shared", null, null, IncludeUserFiles: false));
        (await capture.Should().ThrowAsync<ShareException>())
            .Which.Code.Should().Be(ShareCodes.ProfileNotFound);
    }

    private static ShareProfileDocument Document(ShareCapture capture, GamePack pack, string name) =>
        new(
            1,
            "profile-" + name,
            name,
            null,
            null,
            pack.EcosystemId,
            pack.DisplayName,
            1,
            new string('0', 64),
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch,
            capture.Payload,
            capture.Attachments,
            capture.Sources,
            capture.ApproximateBytes);

    private sealed class Fixture : IDisposable
    {
        private readonly HttpClient _http;

        private Fixture(
            string root,
            HttpClient http,
            RecipeRuntime runtime,
            GamePack pack,
            LoaderLayout layout,
            ContentProfiles profiles)
        {
            Root = root;
            _http = http;
            Runtime = runtime;
            Pack = pack;
            Layout = layout;
            Profiles = profiles;
        }

        public string Root { get; }

        public RecipeRuntime Runtime { get; }

        public GamePack Pack { get; }

        public LoaderLayout Layout { get; }

        public ContentProfiles Profiles { get; }

        public static Fixture Create()
        {
            var root = Path.Combine(
                Path.GetTempPath(), "re-recipes-share-tests", Guid.NewGuid().ToString("n"));
            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(data);
            var http = new HttpClient();
            var options = new ModuleOptions(
                false,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["RL_STEAM_ROOT"] = Path.Combine(root, "absent-steam"),
                }).WithSettings(["RL_STEAM_ROOT"]);
            var runtime = new RecipeRuntime(
                new ProductPaths(data, Path.Combine(root, "config"), Path.Combine(root, "cache")),
                options,
                PackCatalog.LoadEmbedded(typeof(RecipesModule).Assembly, RecipeTestProviders.Vocabulary),
                RecipeTestProviders.WithCatalog(
                ThunderstorePackageSourceProvider.LoadEmbeddedCatalog()),
                http,
                processes: null,
                allowEffects: false);
            var pack = runtime.Find("repo")
                ?? throw new InvalidOperationException("The embedded catalog has no 'repo' pack.");
            var layout = runtime.Layout(pack, app: null);
            var profiles = (ContentProfiles)runtime.Profiles(
                pack, layout, runtime.Loader(pack, layout));
            return new Fixture(root, http, runtime, pack, layout, profiles);
        }

        public RecipeShareGame Share() => new(Runtime, Pack, packages: null);

        public ShareLocalTarget Target(string profile) => new(
            Pack.EcosystemId,
            Pack.DisplayName,
            $"{Pack.Id}/{profile}",
            profile,
            null,
            "test profile",
            0);

        public void Dispose()
        {
            _http.Dispose();
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
