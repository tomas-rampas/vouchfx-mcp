using System.Text.Json;

namespace Vouchfx.Mcp.Tests;

/// <summary>
/// The site's offline fallback fact names the engine release <c>ENGINE_PIN</c> pins.
/// </summary>
/// <remarks>
/// The site build reads <c>site/facts-fallback.json</c> only when the live release lookup is
/// unavailable, so a stale value stays invisible until the day the lookup fails and the landing page
/// publishes an old release. This test fails the pin bump that forgets the file.
/// </remarks>
public class FactsFallbackPinParityTests
{
    private const string FallbackFile = "site/facts-fallback.json";

    private static readonly string[] ExpectedKeys = ["community_provider_count", "engine_release"];

    [Fact]
    public void FactsFallback_HasExactlyTheExpectedKeys_AsStrings()
    {
        using var document = ReadFallback();

        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        var properties = document.RootElement.EnumerateObject().ToArray();

        Assert.Equal(
            ExpectedKeys,
            properties.Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        Assert.All(properties, property => Assert.Equal(JsonValueKind.String, property.Value.ValueKind));
    }

    [Fact]
    public void FactsFallback_EngineRelease_EqualsTheEnginePinVersion()
    {
        var pin = EnginePin.Load(RepoLayout.ResolveEnginePinPath());
        Assert.False(
            string.IsNullOrWhiteSpace(pin.Version),
            "ENGINE_PIN yielded an empty version token, so the comparison would pass vacuously.");

        using var document = ReadFallback();
        var release = document.RootElement.GetProperty("engine_release").GetString();

        Assert.True(
            string.Equals(release, pin.Version, StringComparison.Ordinal),
            $"{FallbackFile} has engine_release {release}, but ENGINE_PIN pins {pin.Version}. "
            + $"Update {FallbackFile} in the same change as the pin.");
    }

    private static JsonDocument ReadFallback()
    {
        var path = Path.Combine(RepoLayout.ResolveRepoRootPath(), FallbackFile);
        Assert.True(File.Exists(path), $"{FallbackFile} was not found; the repository root walk may be broken.");
        return JsonDocument.Parse(File.ReadAllText(path));
    }
}
