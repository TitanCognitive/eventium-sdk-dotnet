// Every URL this package publishes must be one somebody fetched.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// Registry metadata is immutable per published version, so a dead link in
// it is permanent for that release. This package family has already shipped
// three: developer.eventium.ai/support/, /sdks/python/ and an invented
// developers@eventium.ai address, all of which looked plausible and none of
// which existed.
//
// The guard is an offline allow-list carrying the date each URL was
// actually fetched, plus the known-bad ones so they cannot come back. It
// walks the FILES for anything URL-shaped rather than checking named
// fields, because the ones that got through were in fields nobody thought
// to check.

using System.Text.RegularExpressions;
using Xunit;

namespace Eventium.Sdk.Tests;

public sealed partial class MetadataTests
{
    /// <summary>
    /// URLs this package may publish, with the date each was last fetched
    /// and found to answer. Adding one means fetching it first.
    /// </summary>
    private static readonly Dictionary<string, string> VerifiedUrls = new(StringComparer.Ordinal)
    {
        ["https://api.eventium.ai"] = "2026-11-11",
        ["https://developer.eventium.ai/sdks/"] = "2026-11-11",
        ["https://www.eventium.ai/contact"] = "2026-11-11",
        ["https://www.apache.org/licenses/LICENSE-2.0"] = "2026-11-11",
        ["https://keepachangelog.com/en/1.1.0/"] = "2026-11-12",
        ["https://semver.org/"] = "2026-11-12",
    };

    /// <summary>Published before, and never to reappear.</summary>
    private static readonly string[] KnownBadUrls =
    [
        "https://developer.eventium.ai/support/",
        "https://developer.eventium.ai/sdks/python/",
        "https://developer.eventium.ai/sdks/python/changelog/",
        "developers@eventium.ai",
    ];

    /// <summary>Files whose contents reach a consumer.</summary>
    private static readonly string[] MetadataFiles =
    [
        "src/Eventium.Sdk/Eventium.Sdk.csproj",
        "README.md",
        "CHANGELOG.md",
        "NOTICE",
    ];

    [GeneratedRegex(@"https?://[^\s<>""')\],;]+")]
    private static partial Regex UrlPattern();

    /// <summary>The sdk/dotnet directory, found by walking up from the test binary.</summary>
    private static string Root
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Eventium.Sdk.sln")))
                {
                    return directory.FullName;
                }
                directory = directory.Parent;
            }
            throw new InvalidOperationException("Could not locate the sdk/dotnet root.");
        }
    }

    private static string Read(string relative)
    {
        var path = Path.Combine(Root, relative);
        Assert.True(File.Exists(path), $"{relative} must ship with this package.");
        return File.ReadAllText(path);
    }

    private static IReadOnlyList<string> PublishedUrls()
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in MetadataFiles)
        {
            foreach (Match match in UrlPattern().Matches(Read(file)))
            {
                found.Add(match.Value.TrimEnd('.', ',', ')'));
            }
        }
        return [.. found];
    }

    [Fact]
    public void TheUrlWalkerFindsSomethingToCheck()
    {
        // Guard the guard, first. A walker that matches nothing approves
        // everything, and an empty result is indistinguishable from a clean
        // one in the test below.
        var found = PublishedUrls();
        Assert.True(found.Count >= 2,
            $"The URL walker found only {found.Count} URLs ({string.Join(", ", found)}); " +
            "it has stopped matching, so the check below would approve anything.");
    }

    [Fact]
    public void EveryPublishedUrlHasBeenFetched()
    {
        foreach (var url in PublishedUrls())
        {
            Assert.True(VerifiedUrls.ContainsKey(url),
                $"'{url}' appears in this package's metadata but is not on the verified " +
                "list. Fetch it, then add it with the date -- registry metadata is " +
                "immutable per version, so a dead link is permanent.");
        }
    }

    [Fact]
    public void NoKnownBadUrlComesBack()
    {
        foreach (var file in MetadataFiles)
        {
            var content = Read(file);
            foreach (var bad in KnownBadUrls)
            {
                Assert.False(content.Contains(bad, StringComparison.Ordinal),
                    $"{file} contains '{bad}', which this package family has already " +
                    "shipped once and which does not exist.");
            }
        }
    }

    [Fact]
    public void TheProjectDeclaresNoRepositoryUrl()
    {
        // Deliberate. The source lives in a private Gitea and NuGet renders
        // RepositoryUrl as a link; a link nobody outside can open is worse
        // than an absent field. This asserts the decision rather than
        // leaving it to be undone by someone filling in a blank.
        var csproj = Read("src/Eventium.Sdk/Eventium.Sdk.csproj");
        Assert.DoesNotContain("<RepositoryUrl>", csproj, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNoticeShipsAndNamesTheOwner()
    {
        // Apache-2.0 section 4(d) obliges a redistributor to propagate
        // NOTICE if one is present. Writing the file is not what discharges
        // that -- the artifact carrying it is, which the pack job checks
        // inside the built .nupkg; this checks the content.
        var notice = Read("NOTICE");
        Assert.StartsWith("Eventium SDK for .NET", notice, StringComparison.Ordinal);
        Assert.Contains("Copyright 2026 Titan Virtual Corp.", notice, StringComparison.Ordinal);
        Assert.Contains("Apache License, Version 2.0", notice, StringComparison.Ordinal);
        // Whitespace-flexible: the NOTICE is hard wrapped, so the phrase
        // legitimately straddles a line break.
        Assert.Matches(@"(?i)\b(no|zero)\s+runtime\s+(package\s+)?references\b", notice);
    }

    [Fact]
    public void ThePackedFilesAreDeclared()
    {
        // The three files the package is obliged to carry are listed in the
        // csproj as Pack=true. A package that ships without them is a
        // licensing problem, not a cosmetic one.
        var csproj = Read("src/Eventium.Sdk/Eventium.Sdk.csproj");
        foreach (var file in new[] { "NOTICE", "LICENSE", "README.md" })
        {
            Assert.Contains($"Include=\"../../{file}\"", csproj, StringComparison.Ordinal);
        }
        Assert.Contains("Pack=\"true\"", csproj, StringComparison.Ordinal);
    }

    [Fact]
    public void TheChangelogIsPresentAndVersioned()
    {
        var changelog = Read("CHANGELOG.md");
        Assert.Contains("## [0.1.0]", changelog, StringComparison.Ordinal);
        Assert.Contains(EventiumClient.Version, changelog, StringComparison.Ordinal);
    }

    [Fact]
    public void TheReadmeDocumentsInstallationHonestly()
    {
        // The package is not on NuGet. A README that shows `dotnet add
        // package` without saying so teaches a command that fails, and
        // "available" is the one claim this programme must not make early.
        var readme = Read("README.md");
        Assert.Contains("dotnet add package Eventium.Sdk", readme, StringComparison.Ordinal);
        Assert.Contains("Not yet", readme, StringComparison.Ordinal);
        Assert.Contains("not published to NuGet", readme, StringComparison.OrdinalIgnoreCase);
    }
}
