// The SDK is checked against the pinned contract, not against itself.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// EveryContractCollectionKeyIsRecognised is the one that matters. It DERIVES
// the required set of page collection keys from the document rather than
// trusting Page.CollectionKeys to be complete, because that list being
// trusted is exactly how SDK-DEFECT-01 happened: "keys" was missing from it
// in all four SDKs that existed, the API-keys listing returned an empty
// collection from a perfectly good response, and three green suites
// certified the bug because every fixture had been written from the code
// instead of from the contract.

using System.Text.Json;
using System.Text.RegularExpressions;
using Eventium;
using Xunit;

namespace Eventium.Sdk.Tests;

public sealed class ContractTests
{
    /// <summary>How deep $ref chains are followed. A cycle must fail, not recurse.</summary>
    private const int MaxRefDepth = 8;

    private static JsonElement? Resolve(JsonElement root, JsonElement? schema, int depth)
    {
        if (schema is not { ValueKind: JsonValueKind.Object } value || depth > MaxRefDepth)
        {
            return null;
        }
        const string Prefix = "#/components/schemas/";
        var reference = JsonReader.String(value, "$ref");
        if (reference is not null && reference.StartsWith(Prefix, StringComparison.Ordinal))
        {
            var components = JsonReader.Get(root, "components");
            if (components is null)
            {
                return null;
            }
            var schemas = JsonReader.Get(components.Value, "schemas");
            if (schemas is null)
            {
                return null;
            }
            var target = JsonReader.Get(schemas.Value, reference[Prefix.Length..]);
            return Resolve(root, target, depth + 1);
        }
        return value;
    }

    /// <summary>Every array-valued property of a 2xx response body.</summary>
    private static SortedSet<string> ContractCollectionKeys()
    {
        var root = Contract.Document;
        var found = new SortedSet<string>(StringComparer.Ordinal);

        var paths = JsonReader.Get(root, "paths");
        if (paths is not { ValueKind: JsonValueKind.Object } pathsValue)
        {
            return found;
        }

        foreach (var path in pathsValue.EnumerateObject())
        {
            if (path.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            foreach (var operation in path.Value.EnumerateObject())
            {
                var responses = JsonReader.Get(operation.Value, "responses");
                if (responses is not { ValueKind: JsonValueKind.Object } responsesValue)
                {
                    continue;
                }
                foreach (var response in responsesValue.EnumerateObject())
                {
                    if (!response.Name.StartsWith('2'))
                    {
                        continue;
                    }
                    var content = JsonReader.Get(response.Value, "content");
                    if (content is null)
                    {
                        continue;
                    }
                    var media = JsonReader.Get(content.Value, "application/json");
                    if (media is null)
                    {
                        continue;
                    }
                    var resolved = Resolve(root, JsonReader.Get(media.Value, "schema"), 0);
                    if (resolved is null)
                    {
                        continue;
                    }
                    var properties = JsonReader.Get(resolved.Value, "properties");
                    if (properties is not { ValueKind: JsonValueKind.Object } propertiesValue)
                    {
                        continue;
                    }
                    foreach (var property in propertiesValue.EnumerateObject())
                    {
                        var resolvedProperty = Resolve(root, property.Value, 0);
                        if (resolvedProperty is not null &&
                            JsonReader.String(resolvedProperty.Value, "type") == "array")
                        {
                            found.Add(property.Name);
                        }
                    }
                }
            }
        }
        return found;
    }

    [Fact]
    public void TheContractStillDeclaresCollectionsToFind()
    {
        // Guard the guard, asserted FIRST rather than relying on a
        // neighbouring test to notice. A derivation that silently stops
        // matching the document's shape requires nothing, and a requirement
        // of nothing is satisfied by anything -- which reads as green and
        // is worse than having no guard at all.
        var derived = ContractCollectionKeys();
        Assert.True(derived.Count >= 5,
            $"The derivation found only {derived.Count} collection keys " +
            $"({string.Join(", ", derived)}); it has stopped matching the document's " +
            "shape, so the guard below would require nothing.");
        Assert.True(derived.Contains("keys"),
            "The contract declares the API-keys listing with a `keys` array; a " +
            "derivation that cannot see it cannot protect against SDK-DEFECT-01.");
    }

    [Fact]
    public void EveryContractCollectionKeyIsRecognised()
    {
        var derived = ContractCollectionKeys();
        Assert.NotEmpty(derived);

        var missing = derived
            .Where(key => !Page.CollectionKeys.Contains(key, StringComparer.Ordinal))
            .ToList();

        Assert.True(missing.Count == 0,
            $"The page reader does not recognise {string.Join(", ", missing)}, so those " +
            "operations would return an empty collection from a successful response. " +
            "Append them to CollectionKeys -- append, never insert, because precedence " +
            "is observable for a response carrying two.");
    }

    [Fact]
    public void TheRecognisedSetIsASupersetNotAnEqualSet()
    {
        // Deliberately NOT equality. Several entries are observed gateway
        // behaviour the contract does not type, and tightening this would
        // delete tolerance the SDK needs.
        Assert.True(Page.CollectionKeys.Count > ContractCollectionKeys().Count);
    }

    [Fact]
    public void TheApiKeysCollectionIsReadByCount()
    {
        // The defect returned an EMPTY collection rather than a wrong one,
        // so the assertion is on the count. Checking items[0]["id"] cannot
        // tell "empty" from "absent".
        using var document = JsonDocument.Parse("""{"keys":[{"id":"k1"},{"id":"k2"}]}""");
        var items = Page.Items(document.RootElement);
        Assert.Equal(2, items.Count);
        Assert.Equal("k1", JsonReader.String(items[0], "id"));
    }

    [Theory]
    [InlineData("""{"keys":"piano"}""")]
    [InlineData("""{"keys":{"a":1}}""")]
    [InlineData("""{"keys":null}""")]
    [InlineData("""{"unrelated":1}""")]
    public void ANonArrayValueIsNotMistakenForAPage(string body)
    {
        // "keys" is an ordinary English word.
        using var document = JsonDocument.Parse(body);
        Assert.Empty(Page.Items(document.RootElement));
    }

    [Fact]
    public void KeysHasTheLowestPrecedence()
    {
        // Appended, not inserted: a response carrying both resolves exactly
        // as it did before "keys" existed.
        using var document = JsonDocument.Parse("""{"items":[1],"keys":[1,2,3]}""");
        Assert.Single(Page.Items(document.RootElement));
    }

    [Fact]
    public void EveryPathIsPublished()
    {
        Assert.NotEmpty(ApiPaths.All);
        foreach (var (name, template) in ApiPaths.All)
        {
            Assert.True(Contract.Publishes(template),
                $"{name} -> {template} is not in the published contract.");
        }
    }

    [Fact]
    public void TheContractPublishesThirtyFourPaths()
    {
        Assert.Equal(34, Contract.Paths.Count);
        Assert.Equal("2026-08-11", Contract.Version);
    }

    [Fact]
    public void NoProjectsOperationIsClaimed()
    {
        var published = Contract.Paths;
        Assert.NotEmpty(published);
        Assert.DoesNotContain(published, path => path.Contains("project", StringComparison.Ordinal));
        Assert.DoesNotContain(ApiPaths.All.Values,
            path => path.Contains("/projects", StringComparison.Ordinal));
    }

    [Fact]
    public void PathTableMatchesPythonSdk()
    {
        // The cross-language check: the path tables must not diverge.
        // Parsed out of the Python source rather than copied, so a change
        // there that is not mirrored here fails rather than drifting.
        var source = PythonSource("python/src/eventium/resources/_shared.py");
        if (source is null)
        {
            return; // unreachable: PythonSource fails rather than returning null
        }

        var marker = source.IndexOf("PATHS: Dict[str, str] = {", StringComparison.Ordinal);
        Assert.True(marker >= 0, "The Python PATHS table moved.");

        // Terminate on a "}" in the first column, not the first "}" in the
        // text: several values contain a {placeholder}.
        var lines = source[marker..].Split('\n').Skip(1).TakeWhile(line => line != "}");
        var entry = new Regex("^\\s*\"([^\"]+)\":\\s*\"([^\"]+)\",?\\s*$", RegexOptions.None,
            TimeSpan.FromSeconds(1));

        var python = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var match = entry.Match(line);
            if (match.Success)
            {
                python[match.Groups[1].Value] = match.Groups[2].Value;
            }
        }

        Assert.True(python.Count >= 20,
            $"Parsed only {python.Count} entries from the Python table; the parser is " +
            "broken, not the tables.");
        Assert.Equal(python.Count, ApiPaths.All.Count);
        foreach (var (name, want) in python)
        {
            Assert.True(ApiPaths.All.TryGetValue(name, out var got), $".NET is missing '{name}'.");
            Assert.Equal(want, got);
        }
    }

    [Fact]
    public void RedactionListMatchesPythonSdk()
    {
        // Requirement 5: the SDKs redact using the SAME name lists. A value
        // redacted in one language and not another is a leak that depends
        // on which client someone happened to use.
        var source = PythonSource("python/src/eventium/_redaction.py");
        if (source is null)
        {
            return;
        }

        var marker = source.IndexOf("SECRET_BODY_KEYS = frozenset(", StringComparison.Ordinal);
        Assert.True(marker >= 0, "SECRET_BODY_KEYS moved in the Python source.");
        var literal = source[marker..];
        literal = literal[..literal.IndexOf(')', StringComparison.Ordinal)];

        var python = literal.Split('\n')
            .Select(line => line.Trim().TrimEnd(','))
            .Where(line => line.StartsWith('"'))
            .Select(line => line.Trim('"'))
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(python.Count >= 5,
            $"Parsed only {python.Count} names; the parser is broken, not the lists.");
        Assert.True(python.SetEquals(Redaction.SecretBodyKeys),
            "The redaction lists have diverged from the Python SDK.");
    }

    /// <summary>
    /// Reads a file from a sibling SDK, or signals that the check did not run.
    /// </summary>
    /// <remarks>
    /// A cross-language check that silently returns reports PASS, which is
    /// worse than a skip: both of these returned early whenever the sibling
    /// source was not on disk, and a summary line could not tell that from a
    /// comparison that had actually happened. Returning null is still
    /// correct when the source genuinely is absent -- a packaged assembly
    /// ships alone -- but a skip and a pass are indistinguishable in a summary
    /// line, and xUnit 2.x cannot report a dynamic skip at all, so absence
    /// FAILS. There is deliberately no opt-out.
    /// </remarks>
    private static string? PythonSource(string relative)
    {
        var source = ReadSiblingSource(relative);
        if (source is not null)
        {
            return source;
        }

        // Absence FAILS by default. xUnit 2.x has no dynamic skip -- Assert.Skip
        // arrived in v3 -- so the obvious `return null` and `if (source is null)
        // return;` reported these tests as PASSED having asserted nothing. A
        // green line for a check that never happened is the exact failure this
        // parity mechanism exists to prevent, reproduced inside it.
        //
        // Failing closed is also the honest default here: every SDK branch
        // carries the full sdk/ tree, so an absent sibling means something is
        // wrong, not that the check is inapplicable.

        Assert.Fail(
            $"The Python SDK source '{relative}' was not found, so this cross-language " +
            $"check did not run -- and it must not report as passed. There is no opt-out: " +
            $"xUnit 2.x cannot report a dynamic skip (Assert.Skip is v3, and the " +
            $"$XunitDynamicSkip$ token is not honoured by this runner -- measured, not " +
            $"assumed), so the only alternatives were failing and passing silently. " +
            $"If an SDK is ever published standalone without its siblings, pin the " +
            $"reference lists next to these tests rather than greening a check that " +
            $"did not run.");
        return null;
    }


    /// <summary>Walks up to the sdk/ root and reads a sibling SDK's file.</summary>
    private static string? ReadSiblingSource(string relative)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relative);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }
            directory = directory.Parent;
        }
        return null;
    }

}
