using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RDCore.SDK.Platform;

/// <summary>
/// The release manifest, <c>release.json</c> at the root of a released platform: what the release is, and what it was built with.
/// </summary>
/// <remarks>
/// RDCore's release workflow writes it into the platform, and publishes a copy beside the release's archive, as
/// <c>rdcore-&lt;version&gt;-&lt;rid&gt;.release.json</c>. A development build has none. It is written in <c>camelCase</c>, and read
/// regardless of case. This record holds what a client chooses a platform by; the manifest's other members, such as the list of its files,
/// are not read.
/// </remarks>
public sealed record class PlatformReleaseManifest
{
    /// <summary>
    /// The name of the release manifest at the platform root.
    /// </summary>
    public const string FileName = "release.json";

    /// <summary>
    /// The largest release manifest that is read, in bytes: 4 MiB, many times what a platform's list of files takes.
    /// </summary>
    public const int MaxBytes = 4 << 20;

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// The version of the manifest's format: 1.
    /// </summary>
    public int Schema { get; init; }

    /// <summary>
    /// The product released: <c>RDCore</c>.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// The version of the platform released, as its <c>rdcore.json</c>'s <c>platformVersion</c> names it.
    /// </summary>
    public string Version { get; init; } = string.Empty;

    /// <summary>
    /// The commit the platform was built from.
    /// </summary>
    public string? Commit { get; init; }

    /// <summary>
    /// The runtime identifier the platform was built for, such as <c>win-x64</c> or <c>osx-arm64</c>: the manifest's <c>rid</c>.
    /// </summary>
    [JsonPropertyName("rid")]
    public string? RuntimeIdentifier { get; init; }

    /// <summary>
    /// How the platform is deployed: <c>framework-dependent</c>, which needs <see cref="Runtime"/> on the machine.
    /// </summary>
    public string? Deployment { get; init; }

    /// <summary>
    /// The RDCore.SDK package the platform was built with.
    /// </summary>
    public PlatformReleasePackage? Sdk { get; init; }

    /// <summary>
    /// The RDCore.SDK.Protocols package the platform was built with; null in a manifest written before the manifest named it, which
    /// <see cref="ProtocolsVersion"/> reads as <see cref="Sdk"/>.
    /// </summary>
    /// <remarks>
    /// RDCore.SDK and RDCore.SDK.Protocols are versioned apart, so the manifest names both, in <c>sdk</c> and <c>protocols</c>. A manifest
    /// without a <c>protocols</c> member, or with a null one, is read by its <c>sdk</c> entry (<see cref="ProtocolsVersion"/>).
    /// </remarks>
    public PlatformReleasePackage? Protocols { get; init; }

    /// <summary>
    /// The .NET runtime the platform runs on.
    /// </summary>
    public PlatformReleaseRuntime? Runtime { get; init; }

    /// <summary>
    /// The RDCore.SDK version the platform was built with, from <see cref="Sdk"/>; null when it names another package, or a version that
    /// is not one.
    /// </summary>
    [JsonIgnore]
    public PlatformVersion? SdkVersion => VersionOf(Sdk, RDCoreSdk.PackageId);

    /// <summary>
    /// The RDCore.SDK.Protocols version the platform was built with: the version of <see cref="Protocols"/>, or, when the manifest has no such
    /// entry, the one of <see cref="Sdk"/> (<see cref="SdkVersion"/>).
    /// </summary>
    /// <remarks>
    /// The fallback is for a manifest written before it named Protocols: every RDCore.SDK of those releases depended on an
    /// RDCore.SDK.Protocols of its own major and minor version. A <see cref="Protocols"/> entry that is present but names another package, or a
    /// version that is not one, is never replaced by <see cref="SdkVersion"/>: a manifest that names a Protocols version it cannot read is not
    /// trusted to be the older form, and this is null. A client that stores one version of a platform stores this one, and must not print it as
    /// a Protocols version when it came from the fallback.
    /// </remarks>
    [JsonIgnore]
    public PlatformVersion? ProtocolsVersion => Protocols is null ? SdkVersion : VersionOf(Protocols, RDCoreSdk.ProtocolsPackageId);

    /// <summary>
    /// Whether the platform was built with an RDCore.SDK.Protocols compatible with <paramref name="protocols"/>, by
    /// <see cref="PlatformVersion.IsCompatibleWith"/>; false when the manifest does not say which one it was built with
    /// (<see cref="ProtocolsVersion"/> is null).
    /// </summary>
    /// <param name="protocols">
    /// The RDCore.SDK.Protocols version a client was built with: <see cref="RDCoreSdk.Version"/>, in the RDCore.SDK.Protocols assembly.
    /// </param>
    public bool IsBuiltWith(PlatformVersion protocols)
    {
        ArgumentNullException.ThrowIfNull(protocols);
        return ProtocolsVersion is { } built && built.IsCompatibleWith(protocols);
    }

    private static PlatformVersion? VersionOf(PlatformReleasePackage? entry, string packageId) =>
        entry is not null && string.Equals(entry.Package, packageId, StringComparison.Ordinal)
            && PlatformVersion.TryParse(entry.Version, out var version)
            ? version
            : null;

    /// <summary>
    /// Reads a release manifest from its content.
    /// </summary>
    /// <param name="utf8Json">The manifest's content, in UTF-8.</param>
    /// <exception cref="InvalidDataException">The content is longer than <see cref="MaxBytes"/>, or not a release manifest.</exception>
    public static PlatformReleaseManifest Parse(ReadOnlySpan<byte> utf8Json) => Parse(utf8Json, FileName);

    /// <summary>
    /// Reads the release manifest of a platform root; null when it has none, as a development build has none.
    /// </summary>
    /// <param name="platformRoot">The platform root.</param>
    /// <exception cref="InvalidDataException">The manifest is longer than <see cref="MaxBytes"/>, or not a release manifest.</exception>
    /// <exception cref="IOException">The manifest cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The manifest cannot be read.</exception>
    public static PlatformReleaseManifest? Read(string platformRoot)
    {
        var file = new FileInfo(Path.Combine(platformRoot, FileName));
        if (!file.Exists)
        {
            return null;
        }

        // the size first, so that no file is read whole for being named release.json.
        return file.Length > MaxBytes
            ? throw TooLarge(file.FullName, file.Length)
            : Parse(File.ReadAllBytes(file.FullName), file.FullName);
    }

    private static PlatformReleaseManifest Parse(ReadOnlySpan<byte> utf8Json, string path)
    {
        if (utf8Json.Length > MaxBytes)
        {
            throw TooLarge(path, utf8Json.Length);
        }

        try
        {
            return JsonSerializer.Deserialize<PlatformReleaseManifest>(utf8Json, Options)
                ?? throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, PlatformMessages.ReleaseManifestIsNotOne, path, "null"));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture, PlatformMessages.ReleaseManifestIsNotOne, path, exception.Message), exception);
        }
    }

    private static InvalidDataException TooLarge(string path, long size) =>
        new(string.Format(CultureInfo.CurrentCulture, PlatformMessages.ReleaseManifestIsTooLarge, path, size, MaxBytes));
}

/// <summary>
/// A package a released platform was built with: the <c>sdk</c> or the <c>protocols</c> of <see cref="PlatformReleaseManifest"/>.
/// </summary>
public sealed record class PlatformReleasePackage
{
    /// <summary>
    /// The package's id: <c>RDCore.SDK</c> in <c>sdk</c>, <c>RDCore.SDK.Protocols</c> in <c>protocols</c>.
    /// </summary>
    public string Package { get; init; } = string.Empty;

    /// <summary>
    /// The package's version, such as <c>0.1.1-alpha</c>.
    /// </summary>
    public string Version { get; init; } = string.Empty;
}

/// <summary>
/// The .NET runtime a released platform runs on: the <c>runtime</c> of <see cref="PlatformReleaseManifest"/>.
/// </summary>
public sealed record class PlatformReleaseRuntime
{
    /// <summary>
    /// The shared framework's name: <c>Microsoft.NETCore.App</c>.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// The oldest version of it the platform runs on, such as <c>10.0.0</c>.
    /// </summary>
    public string MinimumVersion { get; init; } = string.Empty;
}
