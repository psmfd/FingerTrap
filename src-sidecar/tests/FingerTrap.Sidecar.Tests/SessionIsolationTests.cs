using System.Text.Json;
using FingerTrap.Sidecar.Runtime;
using Xunit;

namespace FingerTrap.Sidecar.Tests;

public sealed class SessionIsolationTests
{
    internal sealed record Entry(string Root, string Workspace, string Id, string Marker);
    internal sealed record Case(string? Profile, string? Read, string Result);
    internal sealed record Fixture(string RuntimeId, string Workspace, string SessionId, Entry[] Entries, Case[] Cases);

    internal static Fixture LoadFixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "RuntimeFixtures", "session-isolation.v1.cases.json");
        return JsonSerializer.Deserialize<Fixture>(File.ReadAllText(path), JsonSerializerOptions.Web)!;
    }

    [Fact]
    public async Task SessionOwnership_SurvivesRebuildingConcurrentProfileContexts()
    {
        var fixture = LoadFixture();
        var app = Path.Combine(Path.GetTempPath(), "synthetic-app");
        var directories = fixture.Entries.ToLookup(row => row.Root, StringComparer.Ordinal);

        async Task CheckAsync(Case scenario)
        {
            var root = "operator";
            if (scenario.Profile is { } id)
            {
                var definition = JsonSerializer.SerializeToElement(new
                {
                    version = 1, id, runtimeId = fixture.RuntimeId, credentialRefs = Array.Empty<object>(),
                });
                if (scenario.Read is null)
                {
                    Assert.Throws<ArgumentException>(() => RuntimeProfile.Parse(definition, app));
                    Assert.Equal("invalid-profile", scenario.Result);
                    return;
                }

                var profile = RuntimeProfile.Parse(definition, app);
                root = Path.GetRelativePath(app, profile.SessionsDir).Replace(Path.DirectorySeparatorChar, '/');
            }

            await Task.Yield();
            Assert.Equal(scenario.Read, root);
            var rows = directories[root];
            if (!rows.Any())
            {
                Assert.Equal("missing-root", scenario.Result);
                return;
            }

            var match = Assert.Single(rows, row => row.Workspace == fixture.Workspace && row.Id == fixture.SessionId);
            Assert.Equal(scenario.Result, match.Marker);
        }

        await Task.WhenAll(fixture.Cases.Select(CheckAsync));
        await Task.WhenAll(fixture.Cases.Select(CheckAsync));
    }
}
