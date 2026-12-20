namespace Pen.Tests;

public class RecipeTests
{
    private const string Good = "default = \"10\"\nversion = '^\\d+$'\n";

    private static RecipeCatalog Load(params (string Path, string Text)[] files) =>
        RecipeCatalog.FromFiles(files.Select(f => KeyValuePair.Create(f.Path, f.Text)));

    private static RecipeCatalog LoadToml(string toml) =>
        Load(("tools/x/tool.toml", toml), ("tools/x/install.sh", "#!/bin/sh\n"));

    private static string Error(Func<object> f) => Assert.Throws<PenException>(() => f()).Message;

    [Fact]
    public void EveryEmbeddedRecipeParses()
    {
        var names = Embedded.ListUnder(RecipeCatalog.Root).Select(p => p.Split('/')[1]).Distinct().ToList();
        Assert.NotEmpty(names);
        foreach (var name in names)
        {
            Assert.True(RecipeCatalog.Embedded.TryGet(name, out var recipe), name);
            Assert.StartsWith("#!", Embedded.ReadText(recipe.InstallPath));
        }
    }

    [Fact]
    public void TheTestRecipeWorksButIsntOffered()
    {
        Assert.True(RecipeCatalog.Embedded.TryGet("pen-test", out var recipe));
        Assert.True(recipe.Hidden);
        Assert.DoesNotContain("pen-test", Listing(RecipeCatalog.Embedded));
        Assert.DoesNotContain("pen-test", RecipeCatalog.Embedded.DescribeAvailable());
    }

    [Fact]
    public void TheDotnetRecipeIsOfferedWithSeveralVersions()
    {
        Assert.True(RecipeCatalog.Embedded.TryGet("dotnet", out var recipe));
        Assert.False(recipe.Hidden);
        Assert.True(recipe.Multiple);
        Assert.Equal("11", recipe.Default);
        Assert.Contains("dotnet", RecipeCatalog.Embedded.DescribeAvailable());
        Assert.Equal(
            [".nuget.org", "builds.dotnet.microsoft.com", "aka.ms", "www.microsoft.com", "crl3.digicert.com", "ocsp.digicert.com"],
            recipe.Allow);
    }

    [Theory]
    [InlineData("6", true)]
    [InlineData("7", true)]
    [InlineData("8", true)]
    [InlineData("9", true)]
    [InlineData("10", true)]
    [InlineData("11", true)]
    [InlineData("5", false)]
    [InlineData("12", false)]
    [InlineData("1", false)]
    [InlineData("08", false)]
    [InlineData("8.0", false)]
    [InlineData("10.0.100", false)]
    [InlineData("100", false)]
    [InlineData("latest", false)]
    [InlineData("lts", false)]
    public void TheDotnetRecipeAcceptsOnlyMajorVersionsThatInstall(string version, bool accepted)
    {
        Assert.True(RecipeCatalog.Embedded.TryGet("dotnet", out var recipe));
        Assert.Equal(accepted, recipe.AcceptsVersion(version));
    }

    [Fact]
    public void TheDotnetRecipeSetsContainerSettingsButNoSingleVersion()
    {
        Assert.True(RecipeCatalog.Embedded.TryGet("dotnet", out var recipe));
        Assert.Equal(
            ["APP_UID", "ASPNETCORE_HTTP_PORTS", "DOTNET_RUNNING_IN_CONTAINER", "DOTNET_GENERATE_ASPNET_CERTIFICATE", "DOTNET_USE_POLLING_FILE_WATCHER",
             "VSTEST_ARTIFACTS_BASE_DIRECTORY", "NUGET_XMLDOC_MODE", "POWERSHELL_DISTRIBUTION_CHANNEL", "DOTNET_NOLOGO", "DOTNET_CLI_TELEMETRY_OPTOUT"],
            recipe.Env.Select(e => e.Key));
        Assert.Contains(new KeyValuePair<string, string>("APP_UID", "1654"), recipe.Env);
        Assert.Contains(new KeyValuePair<string, string>("VSTEST_ARTIFACTS_BASE_DIRECTORY", "/tmp"), recipe.Env);
        Assert.Contains(new KeyValuePair<string, string>("ASPNETCORE_HTTP_PORTS", "8080"), recipe.Env);
        Assert.Contains(new KeyValuePair<string, string>("DOTNET_CLI_TELEMETRY_OPTOUT", "1"), recipe.Env);
        foreach (var leftOut in new[] { "DOTNET_VERSION", "ASPNET_VERSION", "DOTNET_SDK_VERSION" })
            Assert.DoesNotContain(recipe.Env, e => e.Key == leftOut);
    }

    private static Recipe Get(string name)
    {
        Assert.True(RecipeCatalog.Embedded.TryGet(name, out var recipe), name);
        Assert.False(recipe.Hidden);
        Assert.Contains(name, RecipeCatalog.Embedded.DescribeAvailable());
        return recipe;
    }

    [Fact]
    public void TheGoRecipeIsOneMinorVersionWithItsModuleProxy()
    {
        var recipe = Get("go");
        Assert.Equal("1.27", recipe.Default);
        Assert.False(recipe.Multiple);
        Assert.Equal(["proxy.golang.org", "sum.golang.org", "storage.googleapis.com"], recipe.Allow);
        Assert.Empty(recipe.Env);
    }

    [Theory]
    [InlineData("1.21", true)]
    [InlineData("1.24", true)]
    [InlineData("1.27", true)]
    [InlineData("1.20", false)]
    [InlineData("1.28", false)]
    [InlineData("1.2", false)]
    [InlineData("1.27.3", false)]
    [InlineData("1.27.0", false)]
    [InlineData("1.021", false)]
    [InlineData("go1.27", false)]
    [InlineData("1", false)]
    [InlineData("latest", false)]
    public void TheGoRecipeAcceptsOnlyMinorVersionsThatInstall(string version, bool accepted) =>
        Assert.Equal(accepted, Get("go").AcceptsVersion(version));

    [Fact]
    public void TheRustRecipeKeepsRustupInTheImageAndCargoInHome()
    {
        var recipe = Get("rust");
        Assert.Equal("stable", recipe.Default);
        Assert.True(recipe.Multiple);
        Assert.Equal(["index.crates.io", "static.crates.io"], recipe.Allow);
        Assert.Equal([new KeyValuePair<string, string>("RUSTUP_HOME", "/usr/local/rustup")], recipe.Env);
        Assert.DoesNotContain(recipe.Env, e => e.Key == "CARGO_HOME");
    }

    [Theory]
    [InlineData("stable", true)]
    [InlineData("1.49", true)]
    [InlineData("1.49.0", true)]
    [InlineData("1.85", true)]
    [InlineData("1.85.0", true)]
    [InlineData("1.85.1", true)]
    [InlineData("1.68.2", true)]
    [InlineData("1.77.2", true)]
    [InlineData("1.99", true)]
    [InlineData("1.99.1", true)]
    [InlineData("1.48", false)]
    [InlineData("1.9", false)]
    [InlineData("1.100", false)]
    [InlineData("1.85.2", false)]
    [InlineData("1.86.1", false)]
    [InlineData("1.99.2", false)]
    [InlineData("1.085", false)]
    [InlineData("beta", false)]
    [InlineData("nightly", false)]
    [InlineData("1", false)]
    public void TheRustRecipeAcceptsOnlyReleasesThatInstall(string version, bool accepted) =>
        Assert.Equal(accepted, Get("rust").AcceptsVersion(version));

    [Fact]
    public void TheJavaRecipeIsUbuntusJdksWithMavenAndGradle()
    {
        var recipe = Get("java");
        Assert.Equal("21", recipe.Default);
        Assert.True(recipe.Multiple);
        Assert.Equal(
            ["repo.maven.apache.org", "repo1.maven.org", "services.gradle.org", "downloads.gradle.org", "plugins.gradle.org", "plugins-artifacts.gradle.org"],
            recipe.Allow);
        Assert.Equal([new KeyValuePair<string, string>("MAVEN_OPTS", "-Daether.connector.http.useSystemProperties=true")], recipe.Env);
    }

    [Theory]
    [InlineData("8", true)]
    [InlineData("11", true)]
    [InlineData("17", true)]
    [InlineData("21", true)]
    [InlineData("25", true)]
    [InlineData("7", false)]
    [InlineData("9", false)]
    [InlineData("22", false)]
    [InlineData("26", false)]
    [InlineData("1.8", false)]
    [InlineData("21.0", false)]
    [InlineData("021", false)]
    [InlineData("latest", false)]
    public void TheJavaRecipeAcceptsOnlyUbuntusJdks(string version, bool accepted) =>
        Assert.Equal(accepted, Get("java").AcceptsVersion(version));

    [Fact]
    public void NpmAndPyPIAreDefaults_SinceNodeAndPythonAreInTheBase()
    {
        var defaults = Allowlist.ParseList(Embedded.ReadText("proxy/allowlist.txt")).ToList();
        string[] expected =
        [
            "registry.npmjs.org", "registry.yarnpkg.com", "repo.yarnpkg.com", "nodejs.org",
            "pypi.org", "files.pythonhosted.org", "releases.astral.sh",
        ];
        foreach (var domain in expected)
            Assert.Contains(domain, defaults);
        Assert.False(RecipeCatalog.Embedded.TryGet("node", out _));
        Assert.False(RecipeCatalog.Embedded.TryGet("python", out _));
    }

    [Fact]
    public void TheCodegraphRecipeIsOneMajorVersionFromNpm()
    {
        var recipe = Get("codegraph");
        Assert.Equal("1", recipe.Default);
        Assert.False(recipe.Multiple);
        Assert.Empty(recipe.Allow);
        Assert.Equal(
            [new KeyValuePair<string, string>("CODEGRAPH_TELEMETRY", "0"), new KeyValuePair<string, string>("CODEGRAPH_NO_UPDATE_CHECK", "1")],
            recipe.Env);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("2", false)]
    [InlineData("1.6", false)]
    [InlineData("1.6.2", false)]
    [InlineData("01", false)]
    [InlineData("latest", false)]
    public void TheCodegraphRecipeAcceptsOnlyMajorVersionsThatInstall(string version, bool accepted) =>
        Assert.Equal(accepted, Get("codegraph").AcceptsVersion(version));

    [Fact]
    public void TheClaudeRecipeIsAnAgentWithAnthropicsDomains_AndNoAutoUpdates()
    {
        var recipe = Get("claude");
        Assert.True(recipe.IsAgent);
        Assert.Equal("latest", recipe.Default);
        Assert.False(recipe.Multiple);
        Assert.Equal([".anthropic.com", ".claude.ai", ".claude.com"], recipe.Allow);
        Assert.Equal(
            [new KeyValuePair<string, string>("DISABLE_AUTOUPDATER", "1"), new KeyValuePair<string, string>("CLAUDE_CODE_DISABLE_AUTOUPDATE", "1")],
            recipe.Env);
    }

    [Fact]
    public void TheCodexRecipeIsAnAgentWithOpenAIsDomains()
    {
        var recipe = Get("codex");
        Assert.True(recipe.IsAgent);
        Assert.Equal("latest", recipe.Default);
        Assert.False(recipe.Multiple);
        Assert.Equal([".openai.com", ".chatgpt.com"], recipe.Allow);
        Assert.Empty(recipe.Env);
    }

    [Fact]
    public void TheCodexRecipeTurnsOffItsUpdateCheckInItsManagedConfig()
    {
        Assert.Equal(
            "# Managed Codex config for the Pen image. Codex is installed in a system path\n"
            + "# and upgraded only by rebuilding the image, so don't check for updates.\ncheck_for_update_on_startup = false\n",
            Embedded.ReadText("tools/codex/managed_config.toml"));
        Assert.Contains(
            "\ninstall -m 0644 /pen-recipe/managed_config.toml /etc/codex/managed_config.toml\n",
            Embedded.ReadText("tools/codex/install.sh"));
    }

    [Fact]
    public void ThePiRecipeIsAnAgentWithAnthropicsAndOpenAIsDomains_AndNoVersionCheck()
    {
        var recipe = Get("pi");
        Assert.True(recipe.IsAgent);
        Assert.Equal("latest", recipe.Default);
        Assert.False(recipe.Multiple);
        Assert.Equal([".anthropic.com", ".claude.ai", ".claude.com", ".openai.com", ".chatgpt.com"], recipe.Allow);
        Assert.Equal([new KeyValuePair<string, string>("PI_SKIP_VERSION_CHECK", "1")], recipe.Env);
    }

    [Fact]
    public void TheOpenCodeRecipeIsAnAgentWithItsOwnAndTheProvidersDomains_AndNoAutoUpdates()
    {
        var recipe = Get("opencode");
        Assert.True(recipe.IsAgent);
        Assert.Equal("latest", recipe.Default);
        Assert.False(recipe.Multiple);
        // OpenCode installs its plugin package from npm at run time: registry.npmjs.org is a default.
        Assert.Equal(
            [".opencode.ai", "models.dev", ".anthropic.com", ".claude.ai", ".claude.com", ".openai.com", ".chatgpt.com"],
            recipe.Allow);
        Assert.Equal([new KeyValuePair<string, string>("OPENCODE_DISABLE_AUTOUPDATE", "1")], recipe.Env);
    }

    [Fact]
    public void AgentsDomainsComeWithTheirRecipes_NotTheDefaults()
    {
        var defaults = Allowlist.ParseList(Embedded.ReadText("proxy/allowlist.txt")).ToList();
        foreach (var agent in RecipeCatalog.Embedded.Recipes.Where(r => r.IsAgent))
            foreach (var domain in agent.Allow)
                Assert.DoesNotContain(domain, defaults);
    }

    [Theory]
    [InlineData("latest", true)]
    [InlineData("2.1.3", true)]
    [InlineData("10.20.30", true)]
    [InlineData("v2.1.3", false)]
    [InlineData("2.1", false)]
    [InlineData("2", false)]
    [InlineData("2.1.3.4", false)]
    [InlineData("2.1.3-beta", false)]
    [InlineData("latest-1", false)]
    [InlineData("stable", false)]
    public void AgentRecipesAcceptLatestOrAnExactRelease(string version, bool accepted)
    {
        var agents = RecipeCatalog.Embedded.Recipes.Where(r => r.IsAgent && !r.Hidden).ToList();
        foreach (var name in new[] { "claude", "codex", "opencode", "pi" })
            Assert.Contains(agents, r => r.Name == name);
        foreach (var agent in agents)
            Assert.True(accepted == agent.AcceptsVersion(version), agent.Name);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("opencode")]
    [InlineData("pi")]
    public void AgentRecipesFromNpmInstallWithTheBasesHelper(string name)
    {
        Assert.Contains($"\nexec /opt/pen/lib/npm-agent.sh {name} ", Embedded.ReadText($"tools/{name}/install.sh"));
        Assert.StartsWith("#!/bin/bash\n", Embedded.ReadText("image/npm-agent.sh"));
        // Off PATH: in /opt/pen, where the agents go, rather than a bin directory.
        Assert.Contains("\nCOPY --chmod=0755 npm-agent.sh /opt/pen/lib/npm-agent.sh\n", Embedded.ReadText("image/Dockerfile"));
    }

    [Theory]
    [InlineData(".codegraph/")]
    [InlineData(".codegraph-building.*/")]
    [InlineData(".codegraph-old.*/")]
    public void TheCodegraphIndexIsIgnoredInEverySession(string name) =>
        Assert.Contains(name, Embedded.ReadText("image/gitignore").Split('\n'));

    [Fact]
    public void AllSettingsAreRead()
    {
        Assert.True(LoadToml("""
            default = "10"
            version = '^\d+$'
            multiple = true
            allow = [".nuget.org", "builds.dotnet.microsoft.com"]

            [env]
            DOTNET_NOLOGO = "1"
            B = "2"
            """).TryGet("x", out var recipe));
        Assert.Equal("10", recipe.Default);
        Assert.True(recipe.Multiple);
        Assert.False(recipe.Hidden);
        Assert.Equal([".nuget.org", "builds.dotnet.microsoft.com"], recipe.Allow);
        Assert.Equal([new("DOTNET_NOLOGO", "1"), new("B", "2")], recipe.Env);
        Assert.Equal("tools/x/install.sh", recipe.InstallPath);
        Assert.True(recipe.AcceptsVersion("8"));
        Assert.False(recipe.AcceptsVersion("8.0"));
    }

    [Fact]
    public void OptionalSettingsDefaultToTheCautiousValue()
    {
        Assert.True(LoadToml(Good).TryGet("x", out var recipe));
        Assert.False(recipe.Multiple);
        Assert.False(recipe.Hidden);
        Assert.Empty(recipe.Allow);
        Assert.Empty(recipe.Env);
    }

    [Theory]
    [InlineData("version = '^\\d+$'", "default is missing")]
    [InlineData("default = \"10\"", "version is missing")]
    [InlineData("default = 10\nversion = '^\\d+$'", "default must be")]
    [InlineData("default = \"\"\nversion = '^\\d+$'", "default must be")]
    [InlineData("default = \"10\"\nversion = 1", "version must be")]
    [InlineData("default = \"10\"\nversion = '('", "isn't a valid regular expression")]
    [InlineData("default = \"ten\"\nversion = '^\\d+$'", "default \"ten\"")]
    [InlineData("default = \"010\"\nversion = '^[1-9]\\d*$'", "default \"010\"")]
    [InlineData("default = \"1;id\"\nversion = '.*'", "default \"1;id\"")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\nmultiple = \"yes\"", "multiple must be")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\nhidden = 1", "hidden must be")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\nallow = \"a.io\"", "allow must be")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\nallow = [\"A.io\"]", "allow: A.io")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\nallow = [1]", "allow: 1")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\nenv = 1", "env must be")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\n\"A B\" = \"1\"", "isn't a valid environment")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nHTTP_PROXY = \"x\"", "is set by pen")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nPEN_X = \"x\"", "is set by pen")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nNUGET_SCRATCH = \"x\"", "is set by pen")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nLD_PRELOAD = \"x\"", "env.LD_PRELOAD would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nNLSPATH = \"x\"", "env.NLSPATH would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nGCONV_PATH = \"x\"", "env.GCONV_PATH would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nGETCONF_DIR = \"x\"", "env.GETCONF_DIR would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nHOSTALIASES = \"x\"", "env.HOSTALIASES would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nLOCPATH = \"x\"", "env.LOCPATH would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nMALLOC_TRACE = \"x\"", "env.MALLOC_TRACE would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nRESOLV_HOST_CONF = \"x\"",
        "env.RESOLV_HOST_CONF would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nTZDIR = \"x\"", "env.TZDIR would point")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nX = 1", "env.X must be")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\n[env]\nX = \"a\\nRUN evil\"", "line break")]
    [InlineData("default = \"10\"\nversion = '^\\d+$'\ndefaults = \"1\"", "unknown key")]
    [InlineData("default = \"10\"\ndefault = \"11\"\nversion = '^\\d+$'", "tools/x/tool.toml:2:")]
    [InlineData("default = ", "tools/x/tool.toml:1:")]
    public void AMalformedToolTomlFails(string toml, string expected)
    {
        var message = Error(() => LoadToml(toml));
        Assert.StartsWith("tools/x/tool.toml", message);
        Assert.Contains(expected, message);
    }

    [Fact]
    public void AMalformedRecipeDirectoryFails()
    {
        Assert.Contains("install.sh is missing", Error(() => Load(("tools/x/tool.toml", Good))));
        Assert.Contains("tool.toml is missing", Error(() => Load(("tools/x/install.sh", "#!/bin/sh\n"))));
        Assert.Contains("must start with #!", Error(() => Load(("tools/x/tool.toml", Good), ("tools/x/install.sh", "echo hi\n"))));
        Assert.Contains("not part of a recipe", Error(() => LoadWith("tools/x/sub/install.sh")));
        Assert.Contains("not part of a recipe", Error(() => LoadWith("tools/x/sub/extra.sh")));
        Assert.Contains("tool.toml is missing", Error(() => LoadWith("tools/y/extra.sh")));
        Assert.Contains("not part of a recipe", Error(() => LoadWith("tools/loose.toml")));
        Assert.Contains("not part of a recipe", Error(() => Load(("tools/X/tool.toml", Good))));
        Assert.Contains("not part of a recipe", Error(() => Load(("tools/a:b/tool.toml", Good))));
        Assert.Contains("not part of a recipe", Error(() => Load(("elsewhere/x/tool.toml", Good))));
    }

    [Fact]
    public void ARecipeKeepsItsOtherFilesInNameOrder()
    {
        var catalog = Load(
            ("tools/x/tool.toml", Good),
            ("tools/x/wrapper.sh", "#!/bin/bash\necho wrapped\n"),
            ("tools/x/install.sh", "#!/bin/sh\n"),
            ("tools/x/a-1.2_b.conf", "key = 1\n"));
        Assert.True(catalog.TryGet("x", out var recipe));
        Assert.Equal(
            [new("a-1.2_b.conf", "key = 1\n"), new("wrapper.sh", "#!/bin/bash\necho wrapped\n")],
            recipe.Files);
        Assert.Equal("tools/x/wrapper.sh", recipe.PathOf("wrapper.sh"));
        Assert.True(LoadToml(Good).TryGet("x", out var plain));
        Assert.Empty(plain.Files);
    }

    [Theory]
    [InlineData(".hidden")]
    [InlineData("..")]
    [InlineData("Dockerfile")]
    [InlineData("Wrapper.sh")]
    [InlineData("-wrapper.sh")]
    [InlineData("_wrapper.sh")]
    [InlineData("a b.sh")]
    [InlineData("a*.sh")]
    [InlineData("a\"b")]
    [InlineData("a\\b")]
    [InlineData("wrapper.sh\n")]
    [InlineData("")]
    public void ARecipeFileWithAnOddNameIsRefused(string name) =>
        Assert.Contains("file name", Error(() => LoadWith($"tools/x/{name}")));

    [Fact]
    public void TheCodeGraphRecipeCarriesItsWrapperWithOneLauncherLine()
    {
        Assert.True(RecipeCatalog.Embedded.TryGet("codegraph", out var recipe));
        var wrapper = Assert.Single(recipe.Files, file => file.Key == "codegraph.sh").Value;
        Assert.StartsWith("#!/bin/bash\n", wrapper);
        Assert.Single(wrapper.Split('\n'), line => line.Contains("@LAUNCHER@", StringComparison.Ordinal));
        Assert.Contains("\nLAUNCHER=@LAUNCHER@\n", wrapper);
    }

    /// <summary>Formats what pen tools prints for <paramref name="catalog"/>, without color.</summary>
    private static string Listing(RecipeCatalog catalog) =>
        OutputStyle.FormatListing(catalog.CreateListing(), color: false) + "\n";

    private static RecipeCatalog LoadWith(string extra) =>
        Load(("tools/x/tool.toml", Good), ("tools/x/install.sh", "#!/bin/sh\n"), (extra, ""));

    [Fact]
    public void TheListingSaysWhatEachToolOffers()
    {
        var catalog = Load(
            ("tools/dotnet/tool.toml", "default = \"10\"\nversion = '^\\d+$'\nmultiple = true\n"),
            ("tools/dotnet/install.sh", "#!/bin/sh\n"),
            ("tools/go/tool.toml", "default = \"1.24\"\nversion = '.*'\n"),
            ("tools/go/install.sh", "#!/bin/sh\n"),
            ("tools/hid/tool.toml", "default = \"1\"\nversion = '.*'\nhidden = true\n"),
            ("tools/hid/install.sh", "#!/bin/sh\n"));
        Assert.Equal("TOOLS:\n  dotnet  default 10, several versions can be installed together\n  go      default 1.24\n", Listing(catalog));
        Assert.Equal("available: dotnet, go", catalog.DescribeAvailable());
    }

    [Fact]
    public void KindAgentIsAccepted_AndTheDefaultIsATool()
    {
        Assert.True(LoadToml(Good + "kind = \"agent\"\n").TryGet("x", out var agent) && agent.IsAgent);
        Assert.True(LoadToml(Good).TryGet("x", out var tool) && !tool.IsAgent);
    }

    [Theory]
    [InlineData("kind = \"tool\"\n")]
    [InlineData("kind = \"\"\n")]
    [InlineData("kind = \"Agent\"\n")]
    [InlineData("kind = true\n")]
    [InlineData("kind = 1\n")]
    [InlineData("kind = [\"agent\"]\n")]
    public void AnyOtherKindIsAnError(string line) =>
        Assert.Contains("kind", Error(() => LoadToml(Good + line)));

    [Fact]
    public void TheListingGroupsAgentsApartFromTools()
    {
        var catalog = Load(
            ("tools/ai/tool.toml", "default = \"latest\"\nversion = '.*'\nkind = \"agent\"\n"),
            ("tools/ai/install.sh", "#!/bin/sh\n"),
            ("tools/robot/tool.toml", "default = \"2\"\nversion = '.*'\nkind = \"agent\"\n"),
            ("tools/robot/install.sh", "#!/bin/sh\n"),
            ("tools/go/tool.toml", "default = \"1.24\"\nversion = '.*'\n"),
            ("tools/go/install.sh", "#!/bin/sh\n"),
            ("tools/hid/tool.toml", "default = \"1\"\nversion = '.*'\nkind = \"agent\"\nhidden = true\n"),
            ("tools/hid/install.sh", "#!/bin/sh\n"));
        Assert.Equal("AGENTS:\n  ai     default latest\n  robot  default 2\n\nTOOLS:\n  go  default 1.24\n", Listing(catalog));
        Assert.Equal("available: ai, go, robot", catalog.DescribeAvailable());
    }

    [Fact]
    public void AnEmptyGroupIsLeftOut()
    {
        var agents = LoadToml(Good + "kind = \"agent\"\n");
        Assert.Equal("AGENTS:\n  x  default 10\n", Listing(agents));
        var hiddenTools = Load(
            ("tools/ai/tool.toml", "default = \"latest\"\nversion = '.*'\nkind = \"agent\"\n"),
            ("tools/ai/install.sh", "#!/bin/sh\n"),
            ("tools/hid/tool.toml", "default = \"1\"\nversion = '.*'\nhidden = true\n"),
            ("tools/hid/install.sh", "#!/bin/sh\n"));
        Assert.Equal("AGENTS:\n  ai  default latest\n", Listing(hiddenTools));
    }

    [Fact]
    public void WithOnlyHiddenRecipesTheListingSaysSo()
    {
        var catalog = LoadToml(Good + "hidden = true\n");
        Assert.Empty(catalog.CreateListing());
        Assert.Equal("none are available yet", catalog.DescribeAvailable());
    }
}
