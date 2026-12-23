using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Packmoat.Architecture.Tests;

/// <summary>
/// The core's own workflows, core/.github/workflows: the public repository runs them with core/ as its root, so they may name only
/// paths inside core/. They cannot run from a subfolder here, so these checks stand in until they do. They also keep the pipeline rules
/// the private repository's workflows keep: actions pinned to full commit SHAs, a read-only token, no secrets, no untrusted triggers.
/// </summary>
public class CoreWorkflowTests
{
    /// <summary>core/: the folder that holds dotnet/ (found by dotnet/Packmoat.sln).</summary>
    private static string CoreRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Packmoat.sln"))) dir = dir.Parent;
        return dir?.Parent?.FullName ?? throw new InvalidOperationException("Packmoat.sln not found above the test output folder.");
    }

    // Every file in the folder, whatever its extension: Actions runs .yaml as well as .yml, and the exact-list test fails on anything new.
    private static IEnumerable<(string Name, string Text)> Workflows() =>
        Directory.GetFiles(Path.Combine(CoreRoot(), ".github", "workflows")).Order(StringComparer.Ordinal)
            .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));

    private static bool InCore(string root, string relative) =>
        File.Exists(Path.Combine(root, relative)) || Directory.Exists(Path.Combine(root, relative));

    // A relative path: a name, a slash and more, not part of a variable ($RUNNER_TEMP/x), an expression (${{ runner.temp }}/x), a URL or
    // an absolute path (/app/host/x).
    private static readonly Regex RelativePath = new(@"(?<![\w.$}{/~:-])(?:\./)?([\w.-]+)/[\w./*-]*", RegexOptions.CultureInvariant);
    // A .. segment: two dots with no other dot or name character on either side, so "cd ..;", "..&&", "../x" and "$X/.." are all caught.
    private static readonly Regex ParentSegment = new(@"(?<![\w.-])\.\.(?![\w.-])", RegexOptions.CultureInvariant);
    // First segments that name no folder in core-image.yml, and only there: a registry host (ghcr.io/x/y, docker.io/x/y), a
    // platform (linux/amd64) and a git ref (refs/heads/main). The repository its guard names (Packmoat/packmoat) is exempt on that one
    // line only (the exemptLine argument of OutsidePaths), so a path that starts with it anywhere else is still caught.
    private static readonly string[] PublisherNotFolders = ["docker.io", "ghcr.io", "linux", "refs"];
    private static readonly Regex PathKey = new(@"^\s*-?\s*(working-directory|global-json-file|cache-dependency-path|path):\s*['""]?([^'""\s]+)", RegexOptions.CultureInvariant);

    /// <summary>
    /// What a workflow names outside <paramref name="root"/>, one line each: a <c>..</c> segment; a relative path whose first segment is
    /// in neither the root nor one of the workflow's working directories; a working-directory or global-json-file that is not in the root;
    /// and the word "hosted" anywhere, comments included. Comments are otherwise not read, and neither is an action reference (<c>uses:</c>) or a service's container image (<c>image:</c>).
    /// A first segment in <paramref name="notFolders"/> is not a path; only <see cref="Publisher"/> is given any (<see cref="PublisherNotFolders"/>).
    /// A line whose trimmed text is exactly <paramref name="exemptLine"/> may also name the repository <c>Packmoat/packmoat</c> (and nothing longer).
    /// </summary>
    internal static IReadOnlyList<string> OutsidePaths(string workflow, string root, IReadOnlyCollection<string>? notFolders = null, string? exemptLine = null)
    {
        notFolders ??= [];
        var found = new List<string>();
        // A step's paths are relative to its working directory. Every working directory must itself be in the root, with no .. segment,
        // so a path found under one is in the root too.
        var bases = workflow.Split('\n').Select(l => PathKey.Match(l))
            .Where(m => m.Success && m.Groups[1].Value == "working-directory" && !m.Groups[2].Value.StartsWith('$'))
            .Select(m => m.Groups[2].Value).Prepend("").Distinct().ToArray();
        foreach (var (raw, number) in workflow.Split('\n').Select((l, i) => (l.TrimEnd('\r'), i + 1)))
        {
            if (raw.Contains("hosted", StringComparison.OrdinalIgnoreCase)) found.Add($"line {number}: names the hosted service: {raw.Trim()}");
            var line = Regex.Replace(raw, @"(^|\s)#.*$", "");
            if (Regex.IsMatch(line, @"^\s*-?\s*(uses|image):")) continue;   // an action or a container image, not a path
            if (ParentSegment.IsMatch(line)) found.Add($"line {number}: a .. segment: {line.Trim()}");
            var exempt = exemptLine is not null && line.Trim() == exemptLine;
            foreach (Match m in RelativePath.Matches(line))
                if (!(exempt && m.Value == "Packmoat/packmoat") && m.Groups[1].Value != ".." && !notFolders.Contains(m.Groups[1].Value) &&!bases.Any(b => InCore(Path.Combine(root, b), m.Groups[1].Value))) found.Add($"line {number}: {m.Value} is not in the repository");
            var key = PathKey.Match(line);
            if (key.Success && !key.Groups[2].Value.StartsWith('$'))
            {
                var value = key.Groups[2].Value.StartsWith("./", StringComparison.Ordinal) ? key.Groups[2].Value[2..] : key.Groups[2].Value;
                if (!InCore(root, value)) found.Add($"line {number}: {key.Groups[1].Value} {value} is not in the repository");
            }
        }
        return found;
    }

    [Fact]   // mutation: a release.yml added
    public void The_core_has_its_codeql_conformance_image_release_dotnet_gitleaks_helm_scorecard_and_templates_workflows() =>
        Assert.Equal(["codeql.yml", "conformance.yml", "core-image.yml", "core-release.yml", "dotnet.yml", "gitleaks.yml", "helm.yml", "scorecard.yml", "templates.yml"],
            Workflows().Select(w => w.Name).ToArray());

    [Fact]   // mutation: working-directory: ../hosted/dotnet in core/.github/workflows/dotnet.yml
    public void The_core_workflows_name_only_paths_inside_core()
    {
        var root = CoreRoot();
        var offenders = Workflows().SelectMany(w => OutsidePaths(w.Text, root, w.Name is Publisher or Releaser ? PublisherNotFolders : null, GuardOf(w.Name))
            .Select(o => $"{w.Name} {o}")).ToArray();
        Assert.True(offenders.Length == 0, "core/.github/workflows runs with core/ as the repository root; these name something outside it:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void The_path_check_catches_a_path_outside_and_accepts_the_paths_inside()
    {
        var root = Directory.CreateTempSubdirectory("packmoat-workflows-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "dotnet"));
            Directory.CreateDirectory(Path.Combine(root, "spec", "check"));
            Directory.CreateDirectory(Path.Combine(root, ".github", "scripts"));
            File.WriteAllText(Path.Combine(root, "dotnet", "global.json"), "{}");
            Directory.CreateDirectory(Path.Combine(root, "dotnet", "tests"));

            const string inside = """
                      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
                      - uses: actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68 # see ../elsewhere and deploy/ in a comment
                        with:
                          global-json-file: dotnet/global.json
                      - name: The image builds from dotnet/ (not pushed)
                        working-directory: dotnet
                        run: dotnet test tests/x.csproj
                      - working-directory: ./spec/check
                        run: dotnet test x --results-directory "$RUNNER_TEMP/results" && cp a ${{ runner.temp }}/out/b
                      - run: .github/scripts/image-smoke.sh packmoat-core:ci /app/host/Packmoat.Server.dll && curl https://example.com/a/b
                        working-directory: ${{ runner.temp }}/x
                """;
            Assert.Empty(OutsidePaths(inside, root));
            // In core-image.yml only, an image name, a platform, a git ref and the guard's repository are not paths.
            const string publisher = """
                        if: github.repository == 'Packmoat/packmoat' && github.ref == 'refs/heads/main'
                        env:
                          IMAGE: ghcr.io/packmoat/packmoat-core
                          image: docker.io/tonistiigi/binfmt:qemu
                          platforms: linux/amd64,linux/arm64
                        run: cosign verify --certificate-identity "https://github.com/${GITHUB_REPOSITORY}/.github/workflows/x.yml@refs/heads/main"
                """;
            Assert.Empty(OutsidePaths(publisher, root, PublisherNotFolders, PublishGuard));
            Assert.Single(OutsidePaths(publisher, root, PublisherNotFolders));            // without the exemption the guard's repository is a path too
            Assert.Equal(6, OutsidePaths(publisher, root).Count);                         // in any other workflow each is a path outside, but the image: line
            // An image: line names a container image (a service's, or an action's input), never a path.
            Assert.Empty(OutsidePaths("        image: edoburu/pgbouncer@sha256:8638aa563607256d3c7440437534195f1066a92b68015d89ae9d6b935b444a6d\n", root));
            Assert.Single(OutsidePaths("        run: docker run edoburu/pgbouncer\n", root));
            Assert.Single(OutsidePaths("        run: dotnet build linux/Packmoat.sln\n", root));
            Assert.Single(OutsidePaths("        if: hashFiles('../x/**') != ''\n", root), o => o.Contains("a .. segment"));   // a condition is read too
            Assert.Single(OutsidePaths("        if: hashFiles('../x/**') != ''\n", root, PublisherNotFolders), o => o.Contains("a .. segment"));
            Assert.Single(OutsidePaths("        if: hashFiles('deploy/x') != ''\n", root));

            Assert.Single(OutsidePaths("        working-directory: ../hosted\n", root), o => o.Contains("a .. segment"));
            Assert.Single(OutsidePaths("        run: cp -R ../x .\n", root));
            Assert.Single(OutsidePaths("        run: dotnet build ./../x\n", root));
            Assert.Single(OutsidePaths("        run: cd ..; x\n", root));
            Assert.Single(OutsidePaths("        run: cd ..&& x\n", root));
            Assert.Single(OutsidePaths("        run: (cd ..)\n", root));
            Assert.Single(OutsidePaths("        run: cd \"$RUNNER_TEMP\"/.. && ls\n", root));
            Assert.Empty(OutsidePaths("        - name: Wait... then a...b and x..y\n", root));
            Assert.Single(OutsidePaths("        global-json-file: global.json\n", root));                 // the root's, not dotnet/'s
            Assert.Single(OutsidePaths("        run: docker build -f deploy/Dockerfile .\n", root));
            Assert.Single(OutsidePaths("        run: dotnet test tests/x.csproj\n", root));               // no working directory holds tests/
            // The private repository's folder name, put together so that this file names no such path itself (CorePathTests).
            Assert.Equal(2, OutsidePaths("        working-directory: " + "core" + "/dotnet\n", root).Count);   // the path, and the working directory
            Assert.Single(OutsidePaths("        run: dotnet build Packmoat.Hosted.sln\n", root));
            Assert.Single(OutsidePaths("        # the hosted image\n", root));
            // The repository name is exempt on the guard line alone: elsewhere, or with a longer name, it is a path outside.
            Assert.Empty(OutsidePaths("        " + PublishGuard + "\n", root, PublisherNotFolders, PublishGuard));
            Assert.Single(OutsidePaths("        run: cat Packmoat/x\n", root, PublisherNotFolders, PublishGuard));
            Assert.Single(OutsidePaths("        run: cat Packmoat/packmoat\n", root, PublisherNotFolders, PublishGuard));
            // A longer name is not the exempt one even when it is the exempt line itself; and the exempt line with more after it is no longer exact.
            var longer = "        " + PublishGuard.Replace("Packmoat/packmoat'", "Packmoat/packmoat-x'") + "\n";
            Assert.Single(OutsidePaths(longer, root, PublisherNotFolders, longer.Trim()));
            Assert.Equal(2, OutsidePaths("        " + PublishGuard + " && cat Packmoat/packmoat\n", root, PublisherNotFolders, PublishGuard).Count);
        }
        catch when (TempDir.Failing(root)) { throw; }
        finally { TempDir.Delete(root); }
    }

    /// <summary>A workflow read as YAML: every step mapping of every job, every <c>uses</c> value (steps and reusable-workflow jobs), the
    /// number of jobs, and why it could not be read (a merge key, or a shape this check does not follow), if it could not.</summary>
    internal sealed record StepWalk(IReadOnlyList<YamlMappingNode> Steps, IReadOnlyList<string> Uses, int Jobs, string? Error);

    /// <summary>A key's value, looked up by the key's text: a tag on the key (<c>!!str uses:</c>) must not hide it.</summary>
    internal static YamlNode? Get(YamlMappingNode m, string key) => m.Children.FirstOrDefault(kv => kv.Key is YamlScalarNode s && s.Value == key).Value;

    /// <summary>The first key of a mapping that carries a tag, if any: such a key is refused, not read.</summary>
    private static bool HasTaggedKey(YamlMappingNode m) => m.Children.Keys.Any(k => k is not YamlScalarNode s || !s.Tag.IsEmpty);

    /// <summary>Walks jobs.*.steps[*] as YAML, so a step in flow style (<c>- {run: x}</c>, <c>steps: [{uses: x}]</c>) is read like any other.</summary>
    internal static StepWalk WalkSteps(string workflow)
    {
        var steps = new List<YamlMappingNode>();
        var uses = new List<string>();
        StepWalk Fail(string why) => new(steps, uses, 0, why);
        void AddUses(YamlMappingNode m) { if (Get(m, "uses") is { } u) uses.Add((u as YamlScalarNode)?.Value ?? "(not text)"); }
        try
        {
            var stream = new YamlStream();
            using (var reader = new StringReader(workflow)) stream.Load(reader);
            var root = (YamlMappingNode)stream.Documents.Single().RootNode;
            if (HasTaggedKey(root)) return Fail("a tagged key at the top of the workflow");
            if (Get(root, "jobs") is not YamlMappingNode jobs) return Fail("jobs: is not a map of jobs");
            if (HasTaggedKey(jobs)) return Fail("a tagged key among the jobs");
            if (Get(jobs, "<<") is not null) return Fail("a merge key (<<) among the jobs");
            foreach (var job in jobs.Children.Values)
            {
                if (job is not YamlMappingNode j) return Fail("a job is not a map");
                if (HasTaggedKey(j)) return Fail("a tagged key in a job");
                if (Get(j, "<<") is not null) return Fail("a merge key (<<) in a job");
                AddUses(j);
                if (Get(j, "steps") is not { } stepsNode) continue;
                if (stepsNode is not YamlSequenceNode sequence) return Fail("a job's steps: is not a list");
                foreach (var step in sequence.Children)
                {
                    if (step is not YamlMappingNode m) return Fail("a step is not a map");
                    if (HasTaggedKey(m)) return Fail("a tagged key in a step");
                    steps.Add(m);
                    AddUses(m);
                }
            }
            return new(steps, uses, jobs.Children.Count, null);
        }
        catch (Exception e) when (e is YamlException or InvalidCastException or InvalidOperationException) { return Fail($"not YAML this check can read: {e.Message}"); }
    }

    /// <summary>A step that runs a command: a <c>run</c> key, or a merge key (<c>&lt;&lt;: *anchor</c>), which could bring one in.</summary>
    private static bool RunsACommand(YamlMappingNode step) => Get(step, "run") is not null || Get(step, "<<") is not null;

    /// <summary>
    /// Where a workflow sets <c>defaults</c>, at the top or in a job. <c>defaults: run: shell: "true {0}"</c> turns every run step into a
    /// no-op (the tests included) and <c>working-directory</c> moves every step; a run step should do what it says, so neither is allowed.
    /// Keys are looked up by their text, in block or flow style; a tagged key, a merge key or a shape that is not read is a problem too.
    /// </summary>
    internal static IReadOnlyList<string> DefaultsProblems(string workflow)
    {
        var problems = new List<string>();
        var walk = WalkSteps(workflow);
        if (walk.Error is not null) problems.Add(walk.Error);
        try
        {
            var stream = new YamlStream();
            using (var reader = new StringReader(workflow)) stream.Load(reader);
            var root = (YamlMappingNode)stream.Documents.Single().RootNode;
            if (Get(root, "defaults") is not null) problems.Add("defaults: at the top of the workflow");
            if (Get(root, "<<") is not null) problems.Add("a merge key (<<) at the top of the workflow");
            if (Get(root, "jobs") is YamlMappingNode jobs)
                foreach (var (name, job) in jobs.Children)
                    if (job is YamlMappingNode j && Get(j, "defaults") is not null) problems.Add($"defaults: in the job {(name as YamlScalarNode)?.Value}");
        }
        catch (Exception e) when (e is YamlException or InvalidCastException or InvalidOperationException) { problems.Add($"not YAML this check can read: {e.Message}"); }
        return problems;
    }

    [Fact]   // mutations in core/.github/workflows/dotnet.yml: a workflow-level defaults: run: shell; a job-level defaults: run: working-directory
    public void No_core_workflow_and_no_job_sets_defaults_so_a_run_step_does_what_it_says()
    {
        var offenders = Workflows().SelectMany(w => DefaultsProblems(w.Text).Select(p => $"{w.Name}: {p}")).ToArray();
        Assert.True(offenders.Length == 0, "A run step must do what it says:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void The_defaults_check_catches_defaults_at_either_level_in_any_style_and_accepts_none()
    {
        const string Plain = "name: x\non: push\njobs:\n  a:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo hi\n";
        const string Job = "  a:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo hi\n";
        Assert.Empty(DefaultsProblems(Plain));
        void Catches(string from, string to, string expect) => CatchesIn(DefaultsProblems, Plain, from, to, expect);
        Catches("jobs:\n", "defaults:\n  run:\n    shell: \"true {0}\"\njobs:\n", "at the top of the workflow");
        Catches("name: x\n", "defaults: {run: {shell: x}}\nname: x\n", "at the top of the workflow");
        Catches("    runs-on:", "    defaults:\n      run:\n        working-directory: x\n    runs-on:", "in the job a");
        Catches(Job, "  a: {defaults: {run: {shell: x}}, runs-on: ubuntu-24.04, steps: [{run: echo hi}]}\n", "in the job a");
        Catches(Job, "  a:\n    {defaults: {run: {working-directory: x}}, runs-on: ubuntu-24.04}\n", "in the job a");
        Catches("name: x\n", "name: x\n!!str defaults:\n  run:\n    shell: x\n", "tagged key");
        Catches("    runs-on:", "    !!str defaults:\n      run:\n        shell: x\n    runs-on:", "tagged key");
        Catches("name: x\n", "name: x\nd: &d {a: 1}\n<<: *d\n", "merge key");
    }

    /// <summary>The action references in a workflow as written (<c>name@ref</c>): those the YAML walk finds, and those a line-by-line read finds.</summary>
    private static IReadOnlyList<string> ActionReferences(string workflow, out string? error)
    {
        var walk = WalkSteps(workflow);
        error = walk.Error;
        return walk.Uses.Concat(Regex.Matches(workflow, @"^\s*-?\s*uses:\s*(\S+)", RegexOptions.Multiline).Select(m => m.Groups[1].Value)).Distinct().ToArray();
    }

    [Fact]
    public void Every_action_in_a_core_workflow_is_pinned_to_a_full_commit_sha()
    {
        var offenders = Workflows().SelectMany(w =>
        {
            var references = ActionReferences(w.Text, out var error);
            return references.Where(u => !u.StartsWith("./", StringComparison.Ordinal) && !Regex.IsMatch(u, @"@[0-9a-f]{40}$")).Select(u => $"{w.Name}: {u}")
                .Concat(error is null ? [] : [$"{w.Name}: {error}"]);
        }).ToArray();
        Assert.True(offenders.Length == 0, "Unpinned actions:\n" + string.Join("\n", offenders));
    }

    /// <summary>The only events a core workflow may run on. Anything else (issue_comment, pull_request_target, workflow_run, ...) can run
    /// with more than a pull request's read-only token, or on text an outsider wrote.</summary>
    private static readonly string[] AllowedTriggers = ["pull_request", "push", "workflow_dispatch"];

    /// <summary>
    /// The two scanners' extra events, neither of which an outsider can start: <c>schedule</c> runs main's workflow, and
    /// <c>branch_protection_rule</c> runs it when an administrator changes a rule. <see cref="ScannerProblems"/> pins each scanner's whole list.
    /// </summary>
    private static readonly Dictionary<string, string[]> ExtraTriggers = new()
    {
        ["codeql.yml"] = ["schedule"],
        ["scorecard.yml"] = ["schedule", "branch_protection_rule"],
    };

    /// <summary>Workflows allowed a cache (actions/cache, or a setup action's cache input). None: a cache is shared state an outside pull
    /// request could poison, and the builds are small.</summary>
    private static readonly string[] AllowedCaches = [];

    private static readonly Regex SecretReference = new(@"\bsecrets\s*(\.|\[)|\bgithub\s*\.\s*token\b|secrets:\s*inherit", RegexOptions.CultureInvariant);

    /// <summary>The events in a workflow's <c>on:</c>, in any of its three forms (a name, a list, or a map of names).</summary>
    internal static IReadOnlyList<string> Triggers(string workflow)
    {
        var lines = workflow.Split('\n').Select(l => Regex.Replace(l.TrimEnd('\r'), @"(^|\s)#.*$", "")).ToArray();
        var at = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^[""']?on[""']?\s*:"));
        if (at < 0) return [];
        var inline = lines[at][(lines[at].IndexOf(':') + 1)..].Trim();
        if (inline.Length > 0) return Regex.Matches(inline, @"[\w-]+").Select(m => m.Value).ToArray();
        var events = new List<string>();
        int? indent = null;
        foreach (var line in lines.Skip(at + 1))
        {
            if (line.Trim().Length == 0) continue;
            var width = line.Length - line.TrimStart().Length;
            if (width == 0) break;
            indent ??= width;
            if (width != indent) continue;
            var m = Regex.Match(line, @"^\s*-?\s*[""']?([\w-]+)[""']?\s*:?");
            if (m.Success) events.Add(m.Groups[1].Value);
        }
        return events;
    }

    /// <summary>
    /// What a workflow does that an outside pull request could abuse, one line each: a trigger not in <see cref="AllowedTriggers"/>; any
    /// secret, the built-in token included; an expression where an outsider's text could become code
    /// (<see cref="WorkflowExpressions.Problems"/>); a cache, unless the workflow is in <see cref="AllowedCaches"/>; and more than a read-only token.
    /// </summary>
    internal static IReadOnlyList<string> HygieneProblems(string name, string workflow)
    {
        var found = new List<string>();
        var triggers = Triggers(workflow);
        if (triggers.Count == 0) found.Add("no on: triggers found");
        var allowed = AllowedTriggers.Concat(ExtraTriggers.GetValueOrDefault(name, [])).ToArray();
        found.AddRange(triggers.Where(t => !allowed.Contains(t)).Select(t => $"trigger {t} is not one of {string.Join(", ", allowed)}"));

        if (!Regex.IsMatch(workflow, @"^permissions:\s*\n\s+contents:\s*read\s*\n(?!\s)", RegexOptions.Multiline)) found.Add("the top-level permissions are not exactly contents: read");
        foreach (var bad in new[] { ": write", "write-all", "id-token", "push: true" })   // push: true: core-image.yml publishes, by digest only
            if (workflow.Contains(bad, StringComparison.Ordinal)) found.Add($"says {bad}");

        foreach (var (raw, number) in workflow.Split('\n').Select((l, i) => (l.TrimEnd('\r'), i + 1)))
        {
            if (SecretReference.IsMatch(raw)) found.Add($"line {number}: a secret or token: {raw.Trim()}");
            if (AllowedCaches.Contains(name)) continue;
            if (Regex.IsMatch(raw, @"^\s*-?\s*cache:")) found.Add($"line {number}: a cache: {raw.Trim()}");
            if (Regex.IsMatch(raw, @"^\s*-?\s*uses:\s*actions/cache\b")) found.Add($"line {number}: actions/cache: {raw.Trim()}");
        }
        found.AddRange(WorkflowExpressions.Problems(workflow));
        return found;
    }

    /// <summary>The one workflow that publishes: the signed core image, only from main in the public repository, never on a pull request.</summary>
    private const string Publisher = "core-image.yml";

    /// <summary>The one workflow that names a release: it retags the image <see cref="Publisher"/> already built and signed, on a version tag.</summary>
    private const string Releaser = "core-release.yml";

    /// <summary>The guard line a workflow may name the repository on (<see cref="OutsidePaths"/>'s exempt line), if it has one.</summary>
    private static string? GuardOf(string name) => name == Publisher ? PublishGuard : name == Releaser ? ReleaseGuard : null;

    /// <summary>
    /// The hygiene problems <see cref="Publisher"/> may have, because publishing needs them: a write permission, an identity token, and the
    /// built-in token as the registry login's password. <see cref="PublisherProblems"/> pins each to exactly that use.
    /// </summary>
    private static bool PublisherMayHave(string problem) => problem is "says : write" or "says id-token" || LoginPassword(problem);

    /// <summary>The built-in token as the registry login's password: the one secret reference <see cref="Publisher"/> and <see cref="Releaser"/> may have.</summary>
    private static bool LoginPassword(string problem) =>
        Regex.IsMatch(problem, @"^line \d+: a secret or token: password: \$\{\{ secrets\.GITHUB_TOKEN \}\}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// <see cref="Publisher"/>'s three jobs, in order, and each one's whole permissions block: build pushes the image by digest; sbom only
    /// reads (it runs syft over the pushed images, which the registry serves to anyone); publish signs, attests and tags.
    /// </summary>
    private static readonly (string Job, string[] Permissions)[] PublisherPermissions =
    [
        ("build", ["contents: read", "packages: write"]),
        ("sbom", ["contents: read"]),
        ("publish", ["contents: read", "packages: write", "id-token: write", "attestations: write"]),
    ];

    /// <summary>
    /// The workflows that may write anything, each with its jobs that set permissions, in order, and each such job's whole permissions
    /// block, exactly: the publisher (<see cref="PublisherPermissions"/>: packages for the image, an identity token to sign, attestations
    /// for its SBOMs and provenance, and a read-only job for the SBOMs); the releaser (packages, to retag that image); CodeQL (security
    /// events, to upload its findings); and Scorecard (security events, and an identity token to publish its results). See <see cref="WriterProblems"/>.
    /// </summary>
    private static readonly Dictionary<string, (string Job, string[] Permissions)[]> Writers = new()
    {
        [Publisher] = PublisherPermissions,
        [Releaser] = [("retag", ["contents: read", "packages: write"])],
        ["codeql.yml"] = [("codeql", ["contents: read", "security-events: write"])],
        ["scorecard.yml"] = [("scorecard", ["contents: read", "security-events: write", "id-token: write"])],
    };

    /// <summary>
    /// What a workflow in <see cref="Writers"/> may write beyond its entry, one line each: permissions anywhere but the top (exactly
    /// contents read) and its listed jobs, in that order; a listed job's block not exactly its entry; a write or an identity token said
    /// anywhere else, comments included, so id-token is said exactly as often as the entry has it (once at most). Any other workflow may
    /// write nothing at all (<see cref="HygieneProblems"/>).
    /// </summary>
    internal static IReadOnlyList<string> WriterProblems(string name, string workflow)
    {
        if (!Writers.TryGetValue(name, out var writers)) return [];
        var found = new List<string>();
        var lines = workflow.Replace("\r\n", "\n").Split('\n');
        var text = string.Join('\n', lines);
        var names = writers.Select(w => w.Job).ToArray();
        if (!Regex.IsMatch(text, @"(?m)^permissions:\n  contents: read\n(?![ \t])")) found.Add("the top-level permissions are not exactly contents: read");
        if (Regex.Matches(text, @"(?m)^\s*permissions:").Count != 1 + writers.Length)
            found.Add($"permissions are set somewhere other than the top and the jobs {string.Join(", ", names)}");
        var blocks = lines.Select((l, i) => (l, i)).Where(x => Regex.IsMatch(x.l, @"^    permissions:\s*$")).Select(x => x.i).ToArray();
        var jobs = blocks.Select(at => lines.Take(at).LastOrDefault(l => Regex.IsMatch(l, @"^  [\w-]+:\s*$"))?.Trim().TrimEnd(':') ?? "(none)").ToArray();
        if (!jobs.SequenceEqual(names)) found.Add($"the jobs with permissions are {string.Join(", ", jobs)}, not {string.Join(", ", names)}");
        foreach (var (job, permissions) in writers)
        {
            var k = Array.IndexOf(jobs, job);
            if (k < 0) { found.Add($"the {job} job sets no permissions of its own"); continue; }
            var block = lines.Skip(blocks[k] + 1).TakeWhile(l => l.StartsWith("      ", StringComparison.Ordinal)).Select(l => l.Trim()).ToArray();
            if (!block.SequenceEqual(permissions))
                found.Add($"the {job} job's permissions are not exactly {string.Join(", ", permissions)}: they are {string.Join(", ", block)}");
        }
        var all = writers.SelectMany(w => w.Permissions).ToArray();
        if (Regex.Matches(text, ": write").Count != all.Count(p => p.EndsWith(": write", StringComparison.Ordinal)))
            found.Add("a write is said somewhere other than the jobs' permissions");
        if (Regex.Matches(text, "id-token").Count != all.Count(p => p.StartsWith("id-token:", StringComparison.Ordinal)))
            found.Add("id-token is said somewhere other than the jobs' permissions");
        if (text.Contains("write-all", StringComparison.Ordinal)) found.Add("says write-all");
        return found;
    }

    /// <summary>The hygiene problems a workflow in <see cref="Writers"/> may have, because <see cref="WriterProblems"/> pins them: a write,
    /// an identity token if its entry has one, and for the publisher the registry login's password (<see cref="PublisherMayHave"/>).</summary>
    private static bool MayHave(string name, string problem) =>
        Writers.TryGetValue(name, out var w)
        && (problem == "says : write" || (problem == "says id-token" && w.Any(j => j.Permissions.Contains("id-token: write"))) || (name == Publisher && PublisherMayHave(problem)) || (name == Releaser && LoginPassword(problem)));

    [Fact]   // mutations: attestations: write in codeql.yml; contents: write in scorecard.yml; id-token: write in codeql.yml
    public void Only_the_publisher_and_the_scanners_may_write_and_each_exactly_what_its_one_job_needs() =>
        Assert.All(Workflows(), w => Assert.True(WriterProblems(w.Name, w.Text).Count == 0, $"{w.Name}:\n" + string.Join("\n", WriterProblems(w.Name, w.Text))));

    [Fact]
    public void The_writer_check_catches_each_wider_permission()
    {
        foreach (var (name, jobs) in Writers)
        {
            var text = Workflows().Single(w => w.Name == name).Text.Replace("\r\n", "\n");
            Assert.Empty(WriterProblems(name, text));
            void Catches(string from, string to, string expect) => CatchesIn(t => WriterProblems(name, t), text, from, to, expect);
            foreach (var (job, permissions) in jobs)
            {
                var last = "      " + permissions[^1] + "\n";
                Catches(last, last + "      actions: write\n", "permissions are not exactly");
                Catches(last, last + "      attestations: read\n", "permissions are not exactly");
                Catches($"\n  {job}:\n", "\n  renamed:\n", "the jobs with permissions are");
            }
            Catches("      contents: read\n", "      contents: write\n", "permissions are not exactly");
            Catches("      contents: read\n", "", "permissions are not exactly");
            Catches("permissions:\n  contents: read\n", "permissions:\n  contents: read\n  security-events: write\n", "the top-level permissions");
            Catches("permissions:\n  contents: read\n", "permissions: write-all\n", "write-all");
            Catches("jobs:\n", "jobs:\n  second:\n    runs-on: ubuntu-24.04\n    permissions:\n      contents: read\n", "permissions are set somewhere other");
            // The first step: the checkout, or in the releaser (which has none) its first action.
            var first = text.Contains("      - uses: actions/checkout@", StringComparison.Ordinal) ? "actions/checkout@" : "docker/setup-buildx-action@";
            Catches($"      - uses: {first}", $"      - env:\n          X: \"id-token\"\n        uses: {first}", "id-token is said");
            Catches($"      - uses: {first}", $"      # attestations: write\n      - uses: {first}", "a write is said");
        }
        // Any other workflow may write nothing, and only the scanners may run on a schedule or on a rule change: the hygiene check says so.
        var dotnet = Workflows().Single(w => w.Name == "dotnet.yml").Text.Replace("\r\n", "\n");
        Assert.Contains("says : write", HygieneProblems("dotnet.yml", dotnet.Replace("  contents: read\n", "  contents: read\n  attestations: write\n")));
        Assert.Contains("says id-token", HygieneProblems("gitleaks.yml", dotnet.Replace("  contents: read\n", "  contents: read\n  id-token: write\n")));
        Assert.Contains("says id-token", HygieneProblems("codeql.yml", dotnet.Replace("  contents: read\n", "  contents: read\n  id-token: write\n")).Where(p => !MayHave("codeql.yml", p)));
        Assert.Contains(HygieneProblems("dotnet.yml", dotnet.Replace("  workflow_dispatch:\n", "  workflow_dispatch:\n  schedule:\n")), p => p.StartsWith("trigger schedule", StringComparison.Ordinal));
        Assert.Contains(HygieneProblems("codeql.yml", dotnet.Replace("  workflow_dispatch:\n", "  workflow_dispatch:\n  branch_protection_rule:\n")),
            p => p.StartsWith("trigger branch_protection_rule", StringComparison.Ordinal));
    }

    [Fact]   // mutations, each in a copy of dotnet.yml: issue_comment; the PR title in a run step; ${{ env.TITLE }} in a run step; secrets['NPM_TOKEN']; github.token; cache: npm
             // and packages: write in dotnet.yml; secrets.NPM_TOKEN in core-image.yml
    public void The_core_workflows_are_safe_for_outside_pull_requests()
    {
        var offenders = Workflows().SelectMany(w => HygieneProblems(w.Name, w.Text).Where(p => !MayHave(w.Name, p))
            .Select(p => $"{w.Name}: {p}")).ToArray();
        Assert.True(offenders.Length == 0, "The public repository takes outside pull requests; these workflows would let one do too much:\n" + string.Join("\n", offenders));
    }

    private const string Safe = """
        name: x
        on:
          pull_request:
          push:
            branches: [main]
          workflow_dispatch:
        permissions:
          contents: read
        jobs:
          x:
            steps:
              - uses: actions/setup-node@949feb2413d6458794dcd2491c4babbbce0c15c1 # v7.1.0
                with:
                  node-version: 22
                  package-manager-cache: false
              - env:
                  TITLE: ${{ github.event.pull_request.title }}
                run: |
                  echo "$TITLE" ${{ runner.temp }}
              - run: echo ${{ github.ref }} ${{ github.sha }} ${{github.repository}}
              - uses: actions/github-script@ed597411d8f924073f98dfc5c65a23a2325f34cd # v8.0.0
                with:
                  result-encoding: string
                  script: |
                    return "${{ github.sha }}" + process.env.TITLE
              - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
                with:
                  ref: ${{ github.sha }}
                  path: ${{ runner.temp }}/x-${{ env.IMAGE }}-${{ steps.a.outputs.b }}
                  repository: ${{ github.repository }}
                  token: ${{ github.actor }}
        """;

    [Fact]
    public void The_hygiene_check_catches_each_risk_and_accepts_a_safe_workflow()
    {
        Assert.Empty(HygieneProblems("x.yml", Safe));
        Assert.Equal(["pull_request", "push", "workflow_dispatch"], Triggers(Safe));
        Assert.Equal(["push", "issue_comment"], Triggers("on: [push, issue_comment]\n"));
        Assert.Equal(["issue_comment"], Triggers("\"on\": issue_comment\n"));

        static void Catches(string from, string to, string expect) => CatchesIn(w => HygieneProblems("x.yml", w), Safe, from, to, expect);
        Catches("  workflow_dispatch:\n", "  workflow_dispatch:\n  issue_comment:\n", "trigger issue_comment");
        Catches("  pull_request:\n", "  pull_request_target:\n", "trigger pull_request_target");
        // A run line may hold only runner.temp, github.ref, github.sha and github.repository (not matrix.<name>).
        const string Run = "echo ${{ github.ref }}", InRun = "in a run: value";
        Catches(Run, "echo \"${{ github.event.pull_request.title }}\"", InRun);
        Catches(Run, "git checkout ${{ github.head_ref }}", InRun);
        Catches(Run, "echo ${{inputs.name}}", InRun);
        Catches("echo \"$TITLE\" ${{ runner.temp }}", "echo \"$TITLE\" ${{ github.event.issue.body }}", InRun);   // in a | block
        Catches(Run, "echo \"${{ env.TITLE }}\"", InRun);
        Catches(Run, "echo ${{ steps.x.outputs.y }}", InRun);
        Catches(Run, "echo ${{ needs.a.outputs.b }}", InRun);
        Catches(Run, "git checkout ${{ github['head_ref'] }}", InRun);
        Catches(Run, "echo ${{ github[\"event\"].pull_request.title }}", InRun);
        Catches(Run, "echo '${{ toJSON(github) }}'", InRun);
        Catches(Run, "echo ${{ vars.X }}", InRun);
        Catches(Run, "echo ${{ format('{0}', github.event.pull_request.title) }}", InRun);
        Catches(Run, "echo ${{ matrix.os }}", InRun);
        Catches("${{github.repository}}", "${{github.repository", "an expression not closed");
        // A with: value may not hold an outsider's text, in any form; a script: input is code, so it gets the run line's allow-list.
        const string Script = "return \"${{ github.sha }}\"", InScript = "in the with: input script", Ref = "ref: ${{ github.sha }}", InRef = "in the with: input ref";
        Catches(Script, "return \"${{ github.event.pull_request.title }}\"", InScript);
        Catches(Script, "return \"${{ env.TITLE }}\"", InScript);
        Catches(Ref, "ref: ${{ github.event.pull_request.head.ref }}", InRef);
        Catches(Ref, "ref: ${{ github.head_ref }}", InRef);
        Catches(Ref, "ref: ${{ GitHub.Head_Ref }}", InRef);                 // expressions are case-insensitive
        Catches(Ref, "ref: ${{ github['head_ref'] }}", InRef);
        Catches(Ref, "ref: ${{ github[\"event\"].pull_request.title }}", InRef);
        Catches(Ref, "ref: ${{ inputs.ref }}", InRef);
        Catches("token: ${{ github.actor }}", "token: ${{ toJSON(github) }}", "an outsider's text in the with: input token");
        Catches("result-encoding: string", "result-encoding: ${{ github.event.comment.body }}", "an outsider's text in the with: input result-encoding");
        Catches("echo ${{ github.ref }}", "echo ${{ secrets['NPM_TOKEN'] }}", "a secret or token");
        Catches("echo ${{ github.ref }}", "echo ${{ secrets.GITHUB_TOKEN }}", "a secret or token");
        Catches("echo ${{ github.ref }}", "echo ${{ github.token }}", "a secret or token");
        Catches("package-manager-cache: false", "cache: npm", "a cache");
        Catches("actions/setup-node@", "actions/cache@", "actions/cache");
        Catches("contents: read", "contents: write", "permissions");
    }

    /// <summary>Applies one mutation to <paramref name="text"/> (<paramref name="from"/>, which must be there, becomes <paramref name="to"/>)
    /// and asserts that <paramref name="check"/> then reports a problem containing <paramref name="expect"/>.</summary>
    private static void CatchesIn(Func<string, IReadOnlyList<string>> check, string text, string from, string to, string expect)
    {
        Assert.Contains(from, text);
        var problems = check(text.Replace(from, to));
        Assert.True(problems.Any(p => p.Contains(expect, StringComparison.Ordinal)), $"{to}: expected \"{expect}\", got:\n" + string.Join("\n", problems));
    }

    /// <summary>The image the public repository publishes. A registry name must be lower case, so it is written out, not built from
    /// github.repository_owner (Packmoat, with a capital P).</summary>
    private const string CoreImage = "ghcr.io/packmoat/packmoat-core";

    /// <summary>The build job's guard (the other two jobs need build): only the public repository's main branch publishes, so a fork, or a run by hand from a branch, does nothing.</summary>
    private const string PublishGuard = "if: github.repository == 'Packmoat/packmoat' && github.ref == 'refs/heads/main'";

    /// <summary>The identity the image is signed with, as the workflow writes it; GITHUB_REPOSITORY is Packmoat/packmoat when it runs.</summary>
    private const string SignerTemplate = "https://github.com/${GITHUB_REPOSITORY}/.github/workflows/core-image.yml@refs/heads/main";

    /// <summary>The issuer of GitHub Actions' identity tokens, which signed it.</summary>
    private const string Issuer = "https://token.actions.githubusercontent.com";

    /// <summary>
    /// What <see cref="Publisher"/> does beyond publishing the signed core image from main, one line each. It runs only on a push to main or
    /// by hand, never on a pull request. Three jobs, in order (<see cref="PublisherPermissions"/>): build, under the one guard
    /// <see cref="PublishGuard"/>, pushes by digest, smoke-tests and finds the platform digests; sbom needs build (so it is skipped with it),
    /// has a read-only token, no login and no secret, and runs the pinned syft (.github/scripts/syft.sh) over each pushed platform image;
    /// publish needs both, signs, verifies as <see cref="SignerTemplate"/>, downloads that run attempt's SBOMs into a fresh folder, checks
    /// that each names the digest it will be attested to, attests each platform's SBOM to that platform's digest and the build provenance to
    /// the index digest, then tags. The built-in token only as the registry login's password, in build and publish; one image name,
    /// <see cref="CoreImage"/>; nothing tagged by the build or pushed by tag, nothing more pushed to the registry, and nothing that lets a
    /// failed command pass. The attestations come before the tags, as the signature does, so a tag never names an image without its SBOMs
    /// and provenance; a failure there leaves the image untagged, as a failed signature does.
    /// </summary>
    internal static IReadOnlyList<string> PublisherProblems(string workflow)
    {
        var found = new List<string>();
        var text = workflow.Replace("\r\n", "\n");
        var code = Regex.Replace(text, @"(?m)^\s*#.*$", "");
        void Require(bool ok, string problem) { if (!ok) found.Add(problem); }

        Require(Regex.IsMatch(text, @"(?m)^on:\n  push:\n    branches: \[main\]\n  workflow_dispatch:\n\npermissions:"),
            "the triggers are not exactly a push to main and workflow_dispatch");
        Require(!text.Contains("pull_request", StringComparison.Ordinal), "the triggers name pull_request");

        // The jobs, as text without comments, and each job's steps.
        var jobs = JobTexts(code);
        Require(jobs.Select(j => j.Name).SequenceEqual(PublisherPermissions.Select(p => p.Job)), "the jobs are not exactly build, sbom and publish, in that order");
        string Job(string name) => jobs.FirstOrDefault(j => j.Name == name).Text ?? "";
        var (build, sbom, publish) = (Job("build"), Job("sbom"), Job("publish"));
        var steps = StepTexts(publish);

        // The guard is on build; the other two need it, so they are skipped with it, and nothing (an if: always()) runs them anyway.
        Require(Regex.Matches(code, @"(?m)^\s*-?\s*if:").Count == 1, "not exactly one if: line (the guard)");
        Require(Regex.IsMatch(build, "(?m)^    " + Regex.Escape(PublishGuard) + "$"), $"the build job's guard is not exactly {PublishGuard}");
        Require(Regex.IsMatch(sbom, @"(?m)^    needs: build$"), "the sbom job does not need the guarded build job");
        Require(Regex.IsMatch(publish, @"(?m)^    needs: \[build, sbom\]$"), "the publish job does not need both the guarded build job and the sbom job");
        Require(Regex.Matches(code, @"(?m)^\s*-?\s*needs:").Count == 2, "needs: is said other than once in sbom and once in publish");

        Require(Regex.IsMatch(text, @"(?m)^permissions:\n  contents: read\n(?![ \t])"), "the top-level permissions are not exactly contents: read");
        foreach (var (job, permissions) in PublisherPermissions)
            Require(Regex.IsMatch(Job(job), @"(?m)^    permissions:\n" + string.Concat(permissions.Select(p => "      " + Regex.Escape(p) + @"\n")) + "(?!      )"),
                $"the {job} job's permissions are not exactly {string.Join(", ", permissions)}");
        Require(Regex.Matches(text, @"(?m)^\s*permissions:").Count == 1 + PublisherPermissions.Length, "permissions are set somewhere other than the top and the three jobs");
        Require(Regex.Matches(text, "packages: write").Count == 2 && Regex.Matches(text, "id-token").Count == 1 && Regex.Matches(text, "attestations").Count == 1,
            "packages: write is said other than twice (build and publish), or id-token or attestations other than once (publish)");
        Require(Regex.IsMatch(build, @"(?m)^    outputs:\n      digest: \$\{\{ steps\.build\.outputs\.digest \}\}\n      amd64: \$\{\{ steps\.platforms\.outputs\.amd64 \}\}\n      arm64: \$\{\{ steps\.platforms\.outputs\.arm64 \}\}\n    steps:\n")
                && Regex.Matches(code, @"(?m)^ {0,4}outputs:").Count == 1,   // a job's outputs (build-push-action's outputs: input is deeper)
            "the build job's outputs are not exactly the index digest and the two platform digests, from its steps");

        // The SBOM job only reads: no login, no secret or token, no signing or attesting, and only the checkout (of syft.sh, without the
        // token) and the upload.
        Require(!SecretReference.IsMatch(sbom) && !Regex.IsMatch(sbom, @"login|password|cosign|attest|id-token|: write", RegexOptions.IgnoreCase),
            "the sbom job logs in, holds a secret or token, signs, attests, or writes");
        Require(Regex.Matches(sbom, @"(?m)^\s*-?\s*uses:\s*(\S+)@").Select(m => m.Groups[1].Value).SequenceEqual(["actions/checkout", "actions/upload-artifact"]),
            "the sbom job uses actions other than the checkout and the upload");
        Require(sbom.Contains("        with:\n          persist-credentials: false\n          sparse-checkout: .github/scripts/syft.sh\n          sparse-checkout-cone-mode: false\n", StringComparison.Ordinal),
            "the sbom job's checkout keeps its credentials, or checks out more than syft.sh");
        Require(sbom.Contains("        env:\n          AMD64: ${{ needs.build.outputs.amd64 }}\n          ARM64: ${{ needs.build.outputs.arm64 }}\n          SYFT_CHECK_FOR_APP_UPDATE: \"false\"\n        run: |\n", StringComparison.Ordinal)
                && sbom.Contains("          out=\"${RUNNER_TEMP}/sboms\"\n          mkdir \"${out}\"\n", StringComparison.Ordinal)
                && sbom.Contains(PlatformDigest, StringComparison.Ordinal)
                && sbom.Contains("            .github/scripts/syft.sh scan \"registry:${IMAGE}@${d}\" --platform \"linux/${arch}\" \\\n"
                                 + "              -o \"spdx-json=${out}/sbom-${arch}.spdx.json\" -o \"syft-json=${out}/sbom-${arch}.syft.json\"\n", StringComparison.Ordinal)
                && Regex.Matches(code, @"syft\.sh").Count == 2,
            "the SBOMs are not made by the pinned syft from each platform's digest in the registry, as SPDX JSON and syft JSON");
        Require(!text.Contains("anchore/sbom-action", StringComparison.Ordinal), "anchore/sbom-action is named");
        Require(!text.Contains("PACKMOAT_TOOL_CACHE", StringComparison.Ordinal), "a tool cache (PACKMOAT_TOOL_CACHE)");

        // The SBOMs pass by this run attempt's artifact, by its exact name, kept a day, into a folder made just before.
        var upload = StepTexts(sbom).Where(s => s.Contains("uses: actions/upload-artifact@", StringComparison.Ordinal)).ToArray();
        var download = steps.Where(s => s.Contains("uses: actions/download-artifact@", StringComparison.Ordinal)).ToArray();
        Require(upload.Length == 1 && download.Length == 1 && Regex.Matches(code, @"uses: actions/(upload|download)-artifact@").Count == 2,
            "not exactly one upload, in the sbom job, and one download, in the publish job");
        var uploadWith = upload.Length == 1 ? With(upload[0]) : "";
        var downloadWith = download.Length == 1 ? With(download[0]) : "";
        Require(uploadWith.StartsWith(ArtifactName, StringComparison.Ordinal) && downloadWith.StartsWith(ArtifactName, StringComparison.Ordinal),
            "the upload and the download do not both name exactly core-image-sboms-${{ github.run_id }}-${{ github.run_attempt }}");
        Require(uploadWith.Contains("          retention-days: 1\n", StringComparison.Ordinal), "the SBOM artifact is not kept for exactly a day (retention-days: 1)");
        Require(uploadWith == ArtifactName + "          path: ${{ runner.temp }}/sboms/\n          retention-days: 1\n          if-no-files-found: error\n",
            "the upload's inputs are not exactly name, path, retention-days: 1 and if-no-files-found: error");
        Require(downloadWith == ArtifactName + "          path: " + SbomFolder + "\n",
            "the download's inputs are not exactly name and path (no run-id, github-token, pattern or other source)");
        var at = Array.IndexOf(steps, download.FirstOrDefault());
        Require(at > 0 && Regex.IsMatch(steps[at - 1], @"^      - name: [^\n]*\n        run: mkdir ""\$\{RUNNER_TEMP\}/core-image-sboms""\n\s*$"),
            "the download does not go into a fresh folder under runner.temp (made by mkdir, without -p, in the step just before)");

        // The digest check: after the download, before the first attest; each SBOM about the platform digest it is attested to.
        var check = Array.FindIndex(steps, s => s.StartsWith("      - name: Check each SBOM names the platform digest it is attested to\n", StringComparison.Ordinal));
        var attests = steps.Select((s, i) => (s, i)).Where(x => x.s.Contains("uses: actions/attest@", StringComparison.Ordinal)).Select(x => x.i).ToArray();
        Require(check >= 0 && at >= 0 && check > at && attests.Length > 0 && attests.All(i => i > check),
            "the digest check is not after the download and before the first attest");
        var checkStep = check >= 0 ? steps[check] : "";
        Require(DigestCheck.All(c => checkStep.Contains(c, StringComparison.Ordinal)) && Regex.Matches(checkStep, @"\bjq -er\b").Count == 3,
            "the digest check does not compare both SBOMs of each platform (syft JSON's manifestDigest, SPDX's described package's SHA256) and the signed index with that platform's digest");
        Require(!Regex.IsMatch(checkStep, @"\bjq\b(?! -er\b)") && !checkStep.Contains("// ", StringComparison.Ordinal),
            "the digest check reads a field without jq -e or with a fallback (//), so a missing field could pass");

        // Two SBOMs, one per platform, each the downloaded file attested to its platform's digest; one build provenance, attested to the
        // index digest the tags name. The attestations are kept by GitHub, not pushed to the registry.
        Require(Regex.Matches(code, @"uses: actions/attest@").Count == 3 && attests.Length == 3, "not exactly three attest steps, in the publish job");
        Require(Regex.Matches(code, @"(?m)^\s+subject-name: \$\{\{ env\.IMAGE \}\}$").Count == 3 && Regex.Matches(code, @"subject-(name|path|checksums):").Count == 3,
            "an attestation names a subject other than IMAGE by digest");
        foreach (var arch in new[] { "amd64", "arm64" })
            Require(publish.Contains($"          subject-digest: ${{{{ needs.build.outputs.{arch} }}}}\n          sbom-path: {SbomFolder}/sbom-{arch}.spdx.json\n", StringComparison.Ordinal),
                $"the linux/{arch} SBOM attested is not the downloaded one, or not to that platform's digest");
        Require(Regex.Matches(code, @"subject-digest:").Count == 3 && Regex.Matches(code, @"sbom-path:").Count == 2
                && Regex.IsMatch(publish, @"\n          subject-digest: \$\{\{ needs\.build\.outputs\.digest \}\}\n\s*- name: Tag"),
            "the build provenance is not attested to the index digest, as the last step before the tags");
        Require(!Regex.IsMatch(code, @"push-to-registry|predicate"), "an attestation is pushed to the registry, or is not the SBOM or the build provenance");

        var lines = text.Split('\n');
        var secretLines = lines.Select((l, i) => (l, i)).Where(x => SecretReference.IsMatch(x.l)).ToArray();
        Require(secretLines.Length == 2 && secretLines.All(s => s.l == "          password: ${{ secrets.GITHUB_TOKEN }}"
                    && lines.Take(s.i).Last(l => Regex.IsMatch(l, @"^\s*-?\s*uses:")).Contains("uses: docker/login-action@", StringComparison.Ordinal))
                && Regex.Matches(build, @"uses: docker/login-action@").Count == 1 && Regex.Matches(publish, @"uses: docker/login-action@").Count == 1,
            "a secret or token other than secrets.GITHUB_TOKEN as the docker/login-action password, once in build and once in publish");

        Require(text.Contains($"\nenv:\n  IMAGE: {CoreImage}\n\njobs:\n", StringComparison.Ordinal), $"the workflow's IMAGE is not {CoreImage}");
        Require(Regex.Matches(code, @"ghcr\.io/").Count == 1, "an image name other than IMAGE's (ghcr.io/ more than once)");
        Require(Regex.Matches(code, @"(?m)^\s*-?\s*IMAGE\s*:").Count == 1, "IMAGE is set more than once (a job's or a step's env: can override the workflow's)");
        Require(Regex.Matches(build, @"        with:\n          persist-credentials: false\n").Count == 1 && Regex.Matches(build, @"uses: actions/checkout@").Count == 1
                && Regex.Matches(code, @"uses: actions/checkout@").Count == 2 && Regex.Matches(code, @"persist-credentials: false").Count == 2
                && Regex.Matches(code, @"persist-credentials").Count == 2,
            "a checkout keeps its credentials (persist-credentials: false is missing), or one is not in build or sbom");

        // The image reaches the registry only by build-push-action's digest push and the one imagetools create after the signature.
        Require(!Regex.IsMatch(code, @"\bdocker\s+(image\s+)?push\b"), "docker push");
        Require(!Regex.IsMatch(code, @"\bdocker\s+(image\s+)?tag\s+\S+\s+""?\$\{?IMAGE\b"), "docker tag to ${IMAGE}");
        Require(!Regex.IsMatch(code, @"\b(crane|oras|skopeo|regctl)\b"), "another registry tool (crane, oras, skopeo or regctl)");
        Require(Regex.Matches(code, @"imagetools\s+create").Count == 1, "imagetools create more than once");
        Require(Regex.Matches(code, @"\bcosign\s+sign").Count == 1, "a cosign sign other than the one by digest");

        Require(!Regex.IsMatch(code, @"(?m)^\s+tags:"), "the build tags the image");
        Require(!Regex.IsMatch(code, @"(?m)^\s+push: true"), "the build pushes by tag (push: true)");
        Require(code.Contains("push-by-digest=true", StringComparison.Ordinal), "the build does not push by digest");
        Require(!code.Contains("continue-on-error", StringComparison.Ordinal), "continue-on-error");
        Require(!Regex.IsMatch(code, @"\|\|\s*(true|:)\b|\|\|\s*:|\|\|\s*echo\b|set \+e"), "a failed command can pass (|| true, || :, || echo or set +e)");

        Require(code.Contains("cosign sign --yes --recursive \"${IMAGE}@${DIGEST}\"", StringComparison.Ordinal), "the index and its images are not signed by digest");
        Require(Regex.IsMatch(code, @"cosign verify \\\n(?:\s+--[^\n]*\\\n){2}\s+""\$\{IMAGE\}@\$\{d\}"" > /dev/null\n"), "the verify is not the whole command, ending > /dev/null");
        Require(code.Contains($"--certificate-identity \"{SignerTemplate}\"", StringComparison.Ordinal), $"the verify does not demand {SignerTemplate}");
        Require(code.Contains($"--certificate-oidc-issuer \"{Issuer}\"", StringComparison.Ordinal), $"the verify does not demand the issuer {Issuer}");
        Require(Regex.Matches(code, @"--certificate-identity\b").Count == 1 && Regex.Matches(code, @"--certificate-oidc-issuer\b").Count == 1
                && !Regex.IsMatch(code, @"--certificate-(identity|oidc-issuer)-regexp"), "the verify's identity or issuer is given twice, or as a pattern (-regexp)");
        Require(code.Contains("if [[ \"${got}\" != \"${DIGEST}\" ]]; then", StringComparison.Ordinal), "the tags are not checked against the signed digest");

        string[] buildOrder = ["id: build", "docker pull \"${IMAGE}@${amd64}\"", "image-smoke.sh packmoat-core:smoke", "port-smoke.sh packmoat-core:smoke", "id: platforms"];
        string[] publishOrder = ["cosign sign", "cosign verify", "uses: actions/download-artifact@", "- name: Check each SBOM names", "uses: actions/attest@", "imagetools create"];
        static bool InOrder(string job, string[] order)
        {
            var positions = order.Select(s => job.IndexOf(s, StringComparison.Ordinal)).ToArray();
            return positions.All(i => i >= 0) && positions.Zip(positions.Skip(1)).All(p => p.First < p.Second);
        }
        Require(InOrder(build, buildOrder), "the build job's steps are not in order: push by digest, pull that image, smoke, PORT smoke, find the platform digests");
        Require(InOrder(publish, publishOrder), "the publish job's steps are not in order: sign, verify, download the SBOMs, check their digests, attest, then tag");
        // Every attest step, not only the first, is between the signature's check and the tags.
        var verify = publish.IndexOf("cosign verify", StringComparison.Ordinal);
        var tag = publish.IndexOf("imagetools create", StringComparison.Ordinal);
        Require(Regex.Matches(publish, @"uses: actions/attest@").All(m => m.Index > verify && m.Index < tag),
            "an attest step is not between the signature's check and the tags");
        return found;
    }

    /// <summary>The artifact that carries the SBOMs from sbom to publish: this run attempt's only, by its exact name.</summary>
    private const string ArtifactName = "          name: core-image-sboms-${{ github.run_id }}-${{ github.run_attempt }}\n";

    /// <summary>The fresh folder the publish job downloads the SBOMs into, and attests them from.</summary>
    private const string SbomFolder = "${{ runner.temp }}/core-image-sboms";

    /// <summary>How the SBOM job and the digest check pick each platform's digest from the build job's outputs.</summary>
    private const string PlatformDigest = "            if [[ \"${arch}\" == amd64 ]]; then d=\"${AMD64}\"; else d=\"${ARM64}\"; fi\n";

    /// <summary>
    /// The digest check's parts, each of which must be in it: its inputs from the build job (by env:, never in the script), exactly the four
    /// files, and for each platform the signed index's digest, syft JSON's <c>.source.metadata.manifestDigest</c> (syft's ImageMetadata) and
    /// the SHA256 checksum of the package the SPDX document DESCRIBES (syft's toRootPackage; SPDX 2.3 JSON field names), each compared with
    /// that platform's digest, a mismatch failing the step.
    /// </summary>
    private static readonly string[] DigestCheck =
    [
        "        env:\n          DIGEST: ${{ needs.build.outputs.digest }}\n          AMD64: ${{ needs.build.outputs.amd64 }}\n          ARM64: ${{ needs.build.outputs.arm64 }}\n        run: |\n",
        "          dir=\"${RUNNER_TEMP}/core-image-sboms\"\n",
        "want=\"$(printf '%s\\n' sbom-amd64.spdx.json sbom-amd64.syft.json sbom-arm64.spdx.json sbom-arm64.syft.json)\"",
        "if [[ \"${files}\" != \"${want}\" ]]; then",
        PlatformDigest,
        "select(.platform.os == \"linux\" and .platform.architecture == $arch) | .digest] | if length == 1 then .[0] else error(",
        "if [[ \"${signed}\" != \"${d}\" ]]; then",
        "'if .source.type == \"image\" and .source.metadata.architecture == $arch then .source.metadata.manifestDigest else error(",
        "\"${dir}/sbom-${arch}.syft.json\")\"",
        "if [[ \"${syft}\" != \"${d}\" ]]; then",
        "[.relationships[] | select(.spdxElementId == \"SPDXRef-DOCUMENT\" and .relationshipType == \"DESCRIBES\") | .relatedSpdxElement] as $root",
        "| if ($root | length) != 1 then error(",
        "| [.packages[] | select(.SPDXID == $root[0])] | if length != 1 then error(",
        "| [.checksums[] | select(.algorithm == \"SHA256\") | .checksumValue] | if length == 1 then \"sha256:\" + .[0] else error(",
        "\"${dir}/sbom-${arch}.spdx.json\")\"",
        "if [[ \"${spdx}\" != \"${d}\" ]]; then",
    ];

    /// <summary>A workflow's jobs, in order: each job's id and its text, from its line to the next job's (block style, two-space indent).</summary>
    private static IReadOnlyList<(string Name, string Text)> JobTexts(string text)
    {
        var start = text.IndexOf("\njobs:\n", StringComparison.Ordinal);
        if (start < 0) return [];
        var body = text[(start + "\njobs:\n".Length)..];
        var heads = Regex.Matches(body, @"(?m)^  ([\w-]+):[ \t]*$");
        return heads.Select((m, i) => (m.Groups[1].Value, body[m.Index..(i + 1 < heads.Count ? heads[i + 1].Index : body.Length)])).ToArray();
    }

    /// <summary>A job's steps, each from its <c>      - </c> line to the next.</summary>
    private static string[] StepTexts(string job) => Regex.Split(job, @"(?m)^(?=      - )").Skip(1).ToArray();

    /// <summary>A step's <c>with:</c> lines, as text (empty if it has none).</summary>
    private static string With(string step) => Regex.Match(step, @"(?m)^        with:\n((?:          [^\n]*\n)*)").Groups[1].Value;

    [Fact]   // mutations: IMAGE ghcr.io/${{ github.repository_owner }}/packmoat-core; pull_request: added; the guard widened or dropped; tag before sign;
             // cosign verify ... || true; a login in the sbom job; the digest check after an attest (each is a case in the self-test below,
             // applied to the real core-image.yml)
    public void The_core_image_is_published_only_from_main_signed_and_then_tagged() =>
        Assert.Empty(PublisherProblems(Workflows().Single(w => w.Name == Publisher).Text));

    [Fact]
    public void The_publisher_check_catches_each_way_to_publish_more_or_unchecked()
    {
        var text = Workflows().Single(w => w.Name == Publisher).Text.Replace("\r\n", "\n");
        Assert.Empty(PublisherProblems(text));
        void Catches(string from, string to, string expect) => CatchesIn(PublisherProblems, text, from, to, expect);

        Catches($"IMAGE: {CoreImage}\n", "IMAGE: ghcr.io/${{ github.repository_owner }}/packmoat-core\n", "the workflow's IMAGE is not");
        Catches("  workflow_dispatch:\n", "  workflow_dispatch:\n  pull_request:\n", "the triggers");
        Catches("    branches: [main]\n", "    branches: [main]\n    paths: ['dotnet/**']\n", "the triggers are not exactly");
        Catches(PublishGuard, PublishGuard + " || github.event_name == 'workflow_dispatch'", "the build job's guard");
        Catches(PublishGuard, "if: github.ref == 'refs/heads/main'", "the build job's guard");
        Catches("    " + PublishGuard + "\n", "", "not exactly one if: line");
        Catches("      - name: Summary\n", "      - if: always()\n        name: Summary\n", "not exactly one if: line");
        // The guard: each other job needs build, and publish needs sbom; none runs on its own.
        Catches("    needs: build\n", "", "the sbom job does not need");
        Catches("    needs: [build, sbom]\n", "    needs: build\n", "the publish job does not need both");
        Catches("    needs: [build, sbom]\n", "    needs: sbom\n", "the publish job does not need both");
        Catches("    needs: [build, sbom]\n", "", "the publish job does not need both");
        Catches("    needs: build\n", "    needs: build\n    if: always()\n", "not exactly one if: line");
        Catches("\n  sbom:\n", "\n  sboms:\n", "the jobs are not exactly build, sbom and publish");
        Catches("jobs:\n", "jobs:\n  second:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo hi\n", "the jobs are not exactly");
        // Each job's permissions, exactly; the sbom job's exactly contents: read.
        Catches("permissions:\n  contents: read\n", "permissions:\n  contents: write\n", "the top-level permissions");
        Catches("      id-token: write\n", "      id-token: write\n      actions: write\n", "the publish job's permissions");
        Catches("      attestations: write\n", "", "the publish job's permissions");
        Catches("    permissions:\n      contents: read\n      packages: write\n    outputs:", "    permissions:\n      contents: read\n      packages: write\n      id-token: write\n    outputs:",
            "the build job's permissions");
        const string SbomPermissions = "    permissions:\n      contents: read\n    steps:\n";
        Catches(SbomPermissions, "    permissions:\n      contents: read\n      packages: read\n    steps:\n", "the sbom job's permissions");
        Catches(SbomPermissions, "    permissions:\n      contents: read\n      id-token: write\n    steps:\n", "the sbom job's permissions");
        Catches(SbomPermissions, "    permissions: read-all\n    steps:\n", "the sbom job's permissions");
        Catches(SbomPermissions, "    steps:\n", "the sbom job's permissions");
        // The sbom job: no login, no secret, no token, only its two actions, and the pinned syft by digest.
        const string Upload = "      - name: Hand the SBOMs to the publish job";
        Catches(Upload, "      - uses: docker/login-action@8aa5831fb8d48d8f76594c7ddde61ae58019f550 # v4.8.0\n        with:\n          registry: ghcr.io\n" + Upload, "the sbom job logs in");
        Catches(Upload, "      - env:\n          T: ${{ secrets.GITHUB_TOKEN }}\n        run: echo hi\n" + Upload, "the sbom job logs in, holds a secret or token");
        Catches(Upload, "      - env:\n          T: ${{ github.token }}\n        run: echo hi\n" + Upload, "the sbom job logs in, holds a secret or token");
        Catches(Upload, "      - uses: actions/setup-node@949feb2413d6458794dcd2491c4babbbce0c15c1 # v7.1.0\n" + Upload, "the sbom job uses actions other than");
        Catches("          sparse-checkout: .github/scripts/syft.sh\n", "", "checks out more than syft.sh");
        Catches("          sparse-checkout: .github/scripts/syft.sh\n          sparse-checkout-cone-mode: false\n", "          sparse-checkout: .github/scripts/syft.sh\n          sparse-checkout-cone-mode: false\n          persist-credentials: true\n",
            "a checkout keeps its credentials");
        Catches(" --platform \"linux/${arch}\" \\\n", " \\\n", "the SBOMs are not made by the pinned syft");
        Catches(".github/scripts/syft.sh scan \"registry:${IMAGE}@${d}\"", "syft scan \"registry:${IMAGE}:main\"", "the SBOMs are not made by the pinned syft");
        Catches("          AMD64: ${{ needs.build.outputs.amd64 }}\n          ARM64: ${{ needs.build.outputs.arm64 }}\n          SYFT", "          AMD64: ${{ needs.build.outputs.arm64 }}\n          ARM64: ${{ needs.build.outputs.amd64 }}\n          SYFT",
            "the SBOMs are not made by the pinned syft");
        Catches("        uses: actions/upload-artifact@", "        uses: anchore/sbom-action@66cbf4bc1f1c0d2edc94016e65bc221b6bb0ad6c # v0.24.3\n      - uses: actions/upload-artifact@", "anchore/sbom-action is named");
        Catches("name: core-image\n", "name: core-image\n# anchore/sbom-action\n", "anchore/sbom-action is named");
        Catches("          SYFT_CHECK_FOR_APP_UPDATE: \"false\"\n", "          SYFT_CHECK_FOR_APP_UPDATE: \"false\"\n          PACKMOAT_TOOL_CACHE: /tmp/x\n", "the SBOMs are not made");
        // The artifact: one name, exact, on both ends; kept a day; nothing found is an error; the download only by name into a fresh folder.
        const string Name = "          name: core-image-sboms-${{ github.run_id }}-${{ github.run_attempt }}\n          path: ${{ runner.temp }}/sboms/\n";
        Catches(Name, "          name: core-image-sboms-${{ github.run_id }}\n          path: ${{ runner.temp }}/sboms/\n", "do not both name exactly");
        Catches("          name: core-image-sboms-${{ github.run_id }}-${{ github.run_attempt }}\n          path: ${{ runner.temp }}/core-image-sboms\n",
            "          name: core-image-sboms\n          path: ${{ runner.temp }}/core-image-sboms\n", "do not both name exactly");
        Catches("          retention-days: 1\n", "          retention-days: 7\n", "kept for exactly a day");
        Catches("          retention-days: 1\n", "", "kept for exactly a day");
        Catches("          if-no-files-found: error\n", "          if-no-files-found: warn\n", "the upload's inputs are not exactly");
        Catches("          if-no-files-found: error\n", "          if-no-files-found: error\n          overwrite: true\n", "the upload's inputs are not exactly");
        const string Into = "          path: ${{ runner.temp }}/core-image-sboms\n";
        Catches(Into, Into + "          run-id: 1\n", "the download's inputs are not exactly");
        Catches(Into, Into + "          github-token: ${{ github.actor }}\n", "the download's inputs are not exactly");
        Catches(Into, Into + "          pattern: '*'\n", "the download's inputs are not exactly");
        Catches(Into, Into + "          repository: other/repo\n", "the download's inputs are not exactly");
        Catches(Into, "          path: ${{ runner.temp }}\n", "the download's inputs are not exactly");
        const string Mkdir = "        run: mkdir \"${RUNNER_TEMP}/core-image-sboms\"\n";
        Catches(Mkdir, "        run: mkdir -p \"${RUNNER_TEMP}/core-image-sboms\"\n", "a fresh folder");
        Catches(Mkdir, "        run: echo hi\n", "a fresh folder");
        Catches("        uses: actions/download-artifact@", "        uses: actions/download-artifact@9000827ccba6bdab643e8b6fd33ac0654aef8333 # v8.0.2\n      - uses: actions/download-artifact@", "not exactly one upload");
        // The SBOMs attested are the downloaded ones, each to its own platform's digest.
        Catches("          sbom-path: ${{ runner.temp }}/core-image-sboms/sbom-amd64.spdx.json\n", "          sbom-path: ${{ runner.temp }}/sbom-amd64.spdx.json\n",
            "the linux/amd64 SBOM attested is not the downloaded one");
        Catches("          sbom-path: ${{ runner.temp }}/core-image-sboms/sbom-amd64.spdx.json\n", "          sbom-path: ${{ runner.temp }}/core-image-sboms/sbom-arm64.spdx.json\n",
            "the linux/amd64 SBOM attested is not the downloaded one");
        Catches("          subject-digest: ${{ needs.build.outputs.arm64 }}\n", "          subject-digest: ${{ needs.build.outputs.amd64 }}\n", "the linux/arm64 SBOM attested");
        // The digest check: there, complete, failing closed, between the download and the first attest.
        var checkStep = Regex.Match(text, @"      - name: Check each SBOM names the platform digest it is attested to\n(?:        [^\n]*\n)+").Value;
        Assert.NotEmpty(checkStep);
        Catches(checkStep, "", "the digest check is not after the download");
        const string Provenance = "      - name: Attest the build provenance";
        Assert.Contains(PublisherProblems(text.Replace(checkStep, "").Replace(Provenance, checkStep + Provenance)), p => p.StartsWith("the digest check is not after", StringComparison.Ordinal));
        Catches(".source.metadata.manifestDigest", ".source.metadata.imageID", "the digest check does not compare");
        Catches("select(.algorithm == \"SHA256\") | .checksumValue]", "select(.algorithm == \"SHA1\") | .checksumValue]", "the digest check does not compare");
        Catches("            if [[ \"${syft}\" != \"${d}\" ]]; then echo", "            if [[ \"${syft}\" == \"${d}\" ]]; then echo", "the digest check does not compare");
        Catches("          ARM64: ${{ needs.build.outputs.arm64 }}\n        run: |\n          dir=", "          ARM64: ${{ needs.build.outputs.amd64 }}\n        run: |\n          dir=", "the digest check does not compare");
        Catches("            syft=\"$(jq -er ", "            syft=\"$(jq -r ", "the digest check");
        Catches(".source.metadata.manifestDigest else", ".source.metadata.manifestDigest // \"\" else", "a fallback (//)");
        Catches("if [[ \"${files}\" != \"${want}\" ]]; then", "if false; then", "the digest check does not compare");
        // Sign, verify, attest, then tag; the image's name, signature and pushes as before.
        Catches("      - uses: sigstore/cosign-installer@", "      - run: docker buildx imagetools create --tag \"${IMAGE}:main\" \"${IMAGE}@${DIGEST}\"\n      - uses: sigstore/cosign-installer@",
            "the publish job's steps are not in order");
        Catches("> /dev/null\n", "> /dev/null || true\n", "a failed command can pass");
        Catches("    timeout-minutes: 20\n", "    timeout-minutes: 20\n    continue-on-error: true\n", "continue-on-error");
        Catches("core-image.yml@refs/heads/main\" \\\n", "cd.yml@refs/heads/main\" \\\n", "the verify does not demand");
        Catches("      - name: Summary\n", "      - name: Summary\n        env:\n          X: ${{ secrets.NPM_TOKEN }}\n", "a secret or token");
        Catches("      - name: Summary\n", "      - name: Summary\n        env:\n          X: ${{ github.token }}\n", "a secret or token");
        Catches("          provenance: false\n", "          provenance: false\n          tags: x\n", "the build tags the image");
        Catches("          provenance: false\n", "          provenance: false\n          push: true\n", "pushes by tag");
        Catches("push-by-digest=true", "push-by-digest=false", "push by digest");
        const string Sign = "          cosign sign --yes --recursive \"${IMAGE}@${DIGEST}\"\n";
        Catches("        env:\n          DIGEST: ${{ needs.build.outputs.digest }}\n        run: |\n          cosign sign",
            "        env:\n          IMAGE: docker.io/evil/core\n          DIGEST: ${{ needs.build.outputs.digest }}\n        run: |\n          cosign sign", "IMAGE is set more than once");
        Catches(Sign, Sign + "          cosign sign --yes \"${IMAGE}:latest\"\n", "a cosign sign other than");
        Catches(Sign, Sign + "          cosign sign-blob --yes x\n", "a cosign sign other than");
        Catches("--certificate-oidc-issuer \"https://token.actions.githubusercontent.com\"", "--certificate-oidc-issuer-regexp \".*\"", "the verify does not demand the issuer");
        Catches("--certificate-oidc-issuer \"https://token.actions.githubusercontent.com\" \\\n",
            "--certificate-oidc-issuer \"https://token.actions.githubusercontent.com\" \\\n              --certificate-identity-regexp \".*\" \\\n", "as a pattern");
        const string Pull = "          docker tag \"${IMAGE}@${amd64}\" packmoat-core:smoke\n";
        Catches(Pull, Pull + "          docker tag packmoat-core:smoke \"${IMAGE}:main\"\n", "docker tag to ${IMAGE}");
        Catches(Pull, Pull + "          docker push \"${IMAGE}:main\"\n", "docker push");
        Catches(Pull, Pull + "          docker image push \"${IMAGE}:main\"\n", "docker push");
        Catches(Pull, Pull + "          crane copy \"${IMAGE}@${amd64}\" \"${IMAGE}:main\"\n", "another registry tool");
        Catches(Pull, Pull + "          oras copy x y\n", "another registry tool");
        Catches(Pull, Pull + "          docker buildx imagetools create --tag \"${IMAGE}:early\" \"${IMAGE}@${DIGEST}\"\n", "imagetools create more than once");
        Catches("          persist-credentials: false\n          sparse", "          sparse", "a checkout keeps its credentials");
        Catches("        with:\n          persist-credentials: false\n      # arm64", "      # arm64", "a checkout keeps its credentials");
        // The provenance to the index digest, kept by GitHub, between the signature's check and the tags.
        Catches("          sbom-path: ${{ runner.temp }}/core-image-sboms/sbom-arm64.spdx.json\n", "          sbom-path: ${{ runner.temp }}/core-image-sboms/sbom-arm64.spdx.json\n          push-to-registry: true\n",
            "pushed to the registry");
        Catches("          subject-digest: ${{ needs.build.outputs.digest }}\n      # Only", "          subject-digest: ${{ needs.build.outputs.amd64 }}\n      # Only", "the build provenance is not attested");
        Catches("          subject-name: ${{ env.IMAGE }}\n          subject-digest: ${{ needs.build.outputs.digest }}\n",
            "          subject-name: ghcr.io/evil/core\n          subject-digest: ${{ needs.build.outputs.digest }}\n", "an attestation names a subject");
        const string Summary = "      - name: Summary\n";
        Catches(Summary, "      - uses: actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6 # v4.2.2\n        with:\n          subject-path: x\n" + Summary,
            "three attest steps");
        // An attestation moved after the tags: the provenance step, cut and put back after the tag step.
        var provenance = Regex.Match(text, @"      - name: Attest the build provenance[^\n]*\n(?:        [^\n]*\n)+").Value;
        Assert.NotEmpty(provenance);
        Catches(provenance, "", "not exactly three attest steps");
        Assert.Contains(PublisherProblems(text.Replace(provenance, "").Replace(Summary, provenance + Summary)),
            p => p.StartsWith("an attest step is not between", StringComparison.Ordinal));
    }

    /// <summary>
    /// The SBOM tool: a pinned syft release, its sha256 checked (from the release's checksums file) before it runs, like actionlint's
    /// (<see cref="The_workflow_linter_runs_a_pinned_checked_release_and_retries_its_download"/>).
    /// </summary>
    [Fact]   // mutations: --retry 3; --retry-all-errors removed; || true after the hash check; the check indented inside an if;
             // the cache written before the check; the check skipped on a cache hit; the tool run from the cache; another release URL
    public void The_sbom_tool_runs_a_pinned_checked_syft_release_and_retries_its_download()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "syft.sh")).Replace("\r\n", "\n");
        Assert.Matches(@"(?m)^version=\d+\.\d+\.\d+$", script);
        Assert.Matches(@"(?m)^sha256=[0-9a-f]{64}$", script);
        Assert.Matches(@"(?m)^set -euo pipefail$", script);
        AssertCurlsUnderStrictMode(script, 1);
        Assert.Matches(@"(?m)^\s*curl -fsSL " + RetryFlags + @" -o ""\$dir/syft\.tar\.gz"" \\$", script);
        Assert.Matches(@"(?m)^\s*""https://github\.com/anchore/syft/releases/download/v\$\{version\}/syft_\$\{version\}_linux_amd64\.tar\.gz""$", script);
        AssertToolCacheOnlyAfterTheCheck(script, "syft");
        Assert.Matches(@"(?m)^echo ""\$\{sha256\}  \$dir/syft\.tar\.gz"" \| sha256sum --check --strict -$", script);
        Assert.Matches(@"(?m)^""\$dir/syft"" ""\$@""$", script);
        AssertNothingSwallowsTheExit(script, "\"$dir/syft\" \"$@\"");
    }

    /// <summary>The job's one guard in <see cref="Releaser"/>: only a version tag of the public repository names a release.</summary>
    private const string ReleaseGuard = "if: github.repository == 'Packmoat/packmoat' && startsWith(github.ref, 'refs/tags/v')";

    /// <summary>The check on the pushed tag, as the workflow writes it: <c>vX.Y.Z</c>, each number 0 or without a leading zero, nothing after it
    /// (no prerelease suffix, no build metadata, no extra segment or path).</summary>
    private const string ReleaseTagCheck = @"if [[ ! ""${GITHUB_REF}"" =~ ^refs/tags/v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; then";

    /// <summary>The actions <see cref="Releaser"/> may use, all of them already used by <see cref="Publisher"/>: no checkout, no build, no attest.</summary>
    private static readonly string[] ReleaserActions = ["docker/setup-buildx-action", "docker/login-action", "sigstore/cosign-installer"];

    /// <summary>
    /// The four steps that decide what is named, by step id, with each one's whole <c>env:</c> and whole <c>run:</c> script, exactly. A line added
    /// to any of them (a flag that skips a check, a second digest, a break out of the loop) is a failure, not a thing the other checks must foresee.
    /// </summary>
    private static readonly (string Id, Dictionary<string, string> Env, string Run)[] ReleaserScripts =
    [
        ("version", new Dictionary<string, string> {  }, """
            set -euo pipefail
            if [[ ! "${GITHUB_REF}" =~ ^refs/tags/v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; then
              echo "${GITHUB_REF} is not a release tag (vX.Y.Z)" >&2
              exit 1
            fi
            echo "version=${BASH_REMATCH[1]}.${BASH_REMATCH[2]}.${BASH_REMATCH[3]}" >> "$GITHUB_OUTPUT"
            echo "minor=${BASH_REMATCH[1]}.${BASH_REMATCH[2]}" >> "$GITHUB_OUTPUT"
            """),
        ("source", new Dictionary<string, string> {  }, """
            set -euo pipefail
            digest="$(docker buildx imagetools inspect --format '{{json .Manifest}}' "${IMAGE}:sha-${GITHUB_SHA}" | jq -r .digest)"
            if [[ ! "${digest}" =~ ^sha256:[0-9a-f]{64}$ ]]; then echo "no image ${IMAGE}:sha-${GITHUB_SHA}: ${digest}" >&2; exit 1; fi
            echo "digest=${digest}" >> "$GITHUB_OUTPUT"
            """),
        ("verify", new Dictionary<string, string> { ["DIGEST"] = "${{ steps.source.outputs.digest }}" }, """
            set -euo pipefail
            platforms="$(docker buildx imagetools inspect --raw "${IMAGE}@${DIGEST}" | jq -r '.manifests[].digest')"
            if [[ "$(wc -l <<< "${platforms}")" -ne 2 ]]; then echo "expected 2 platform images, got: ${platforms}" >&2; exit 1; fi
            for p in ${platforms}; do
              if [[ ! "${p}" =~ ^sha256:[0-9a-f]{64}$ ]]; then echo "not an image digest: ${p}" >&2; exit 1; fi
              revision="$(docker buildx imagetools inspect --format '{{json .Image}}' "${IMAGE}@${p}" | jq -r 'if has("config") then . else (.[] | select(type == "object")) end | (.config.Labels // {})["org.opencontainers.image.revision"] // ""')"
              if [[ "${revision}" != "${GITHUB_SHA}" ]]; then echo "${IMAGE}@${p} is revision ${revision}, not ${GITHUB_SHA}" >&2; exit 1; fi
            done
            for d in "${DIGEST}" ${platforms}; do
              cosign verify \
                --certificate-identity "https://github.com/${GITHUB_REPOSITORY}/.github/workflows/core-image.yml@refs/heads/main" \
                --certificate-oidc-issuer "https://token.actions.githubusercontent.com" \
                --certificate-github-workflow-sha "${GITHUB_SHA}" \
                "${IMAGE}@${d}" > /dev/null
              echo "verified ${IMAGE}@${d}"
            done
            """),
        ("tag", new Dictionary<string, string> { ["DIGEST"] = "${{ steps.source.outputs.digest }}", ["VERSION"] = "${{ steps.version.outputs.version }}", ["MINOR"] = "${{ steps.version.outputs.minor }}" }, """
            set -euo pipefail
            versions=()
            while IFS= read -r v; do versions+=("${v}"); done < <(git ls-remote --tags --refs "https://github.com/${GITHUB_REPOSITORY}.git" 'v*' | sed 's#.*refs/tags/v##' | grep -E '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' | sort -V)
            if [[ " ${versions[*]} " != *" ${VERSION} "* ]]; then echo "${VERSION} is not among the release tags of ${GITHUB_REPOSITORY}" >&2; exit 1; fi
            if out="$(docker buildx imagetools inspect --format '{{json .Manifest}}' "${IMAGE}:${VERSION}" 2>&1)"; then
              existing="$(jq -r .digest <<< "${out}")"
              if [[ "${existing}" != "${DIGEST}" ]]; then echo "${IMAGE}:${VERSION} already names ${existing}, not ${DIGEST}: a release tag is never moved" >&2; exit 1; fi
            elif [[ "${out}" != *"not found"* ]]; then
              echo "cannot tell whether ${IMAGE}:${VERSION} exists: ${out}" >&2
              exit 1
            fi
            tags=("${VERSION}")
            if [[ "${versions[${#versions[@]}-1]}" == "${VERSION}" ]]; then tags+=(latest); fi
            minor_highest="$(printf '%s\n' "${versions[@]}" | grep -E "^${MINOR//./\\.}\.[0-9]+$" | tail -n 1)"
            if [[ "${minor_highest}" == "${VERSION}" ]]; then tags+=("${MINOR}"); fi
            args=()
            for tag in "${tags[@]}"; do args+=(--tag "${IMAGE}:${tag}"); done
            docker buildx imagetools create "${args[@]}" "${IMAGE}@${DIGEST}"
            for tag in "${tags[@]}"; do
              got="$(docker buildx imagetools inspect --format '{{json .Manifest}}' "${IMAGE}:${tag}" | jq -r .digest)"
              if [[ "${got}" != "${DIGEST}" ]]; then echo "${IMAGE}:${tag} is ${got}, not the signed ${DIGEST}" >&2; exit 1; fi
              echo "${IMAGE}:${tag} is ${DIGEST}"
            done
            echo "tags=${tags[*]}" >> "$GITHUB_OUTPUT"
            """),
    ];

    /// <summary>
    /// What <see cref="Releaser"/> does beyond retagging, one line each. It never builds, pushes by digest, signs or attests: a rebuild under a
    /// tag would be another image, signed as this workflow on a tag, and the documented cosign and attestation checks would fail. It runs
    /// only on a push of a <c>v*.*.*</c> tag; one job under the one guard <see cref="ReleaseGuard"/>; a read-only token at the top and only
    /// contents read and packages write on the job (no identity token, no attestations); the built-in token only as the registry login's
    /// password; one image name, <see cref="CoreImage"/>; only the actions in <see cref="ReleaserActions"/>; no expression in a run step
    /// (values come through env); the tag checked as <see cref="ReleaseTagCheck"/>; the source digest read once; its signature, and each
    /// platform image's, verified as <see cref="SignerTemplate"/> and the issuer; one imagetools create, of the tags that move (X.Y.Z always; X.Y and latest only for the highest version, see
    /// <see cref="RetagProblems"/>); every tag moved checked against that digest; the scripts of the steps in <see cref="ReleaserScripts"/> exactly as
    /// pinned (so a line added anywhere in them fails); and the steps in that order.
    /// </summary>
    internal static IReadOnlyList<string> ReleaserProblems(string workflow)
    {
        var found = new List<string>();
        var text = workflow.Replace("\r\n", "\n");
        var code = Regex.Replace(text, @"(?m)^\s*#.*$", "");
        void Require(bool ok, string problem) { if (!ok) found.Add(problem); }

        Require(Regex.IsMatch(text, @"(?m)^on:\n  push:\n    tags: \['v\*\.\*\.\*'\]\n\npermissions:"), "the triggers are not exactly a push of a v*.*.* tag");
        Require(!text.Contains("pull_request", StringComparison.Ordinal) && !text.Contains("workflow_dispatch", StringComparison.Ordinal), "the triggers name pull_request or workflow_dispatch");

        var jobs = text.IndexOf("\njobs:\n", StringComparison.Ordinal);
        Require(jobs >= 0 && Regex.Matches(text[jobs..], @"(?m)^  [\w-]+:\s*$").Count == 1, "not exactly one job");
        Require(Regex.Matches(code, @"(?m)^\s*-?\s*if:").Count == 1, "not exactly one if: line (the guard)");
        Require(Regex.IsMatch(text, "(?m)^    " + Regex.Escape(ReleaseGuard) + "$"), $"the job's guard is not exactly {ReleaseGuard}");

        Require(Regex.IsMatch(text, @"(?m)^permissions:\n  contents: read\n(?![ \t])"), "the top-level permissions are not exactly contents: read");
        Require(Regex.IsMatch(text, @"(?m)^    permissions:\n      contents: read\n      packages: write\n(?!      )"), "the job's permissions are not exactly contents read and packages write");
        Require(Regex.Matches(text, @"(?m)^\s*permissions:").Count == 2, "permissions are set somewhere other than the top and the job");
        Require(Regex.Matches(text, ": write").Count == 1 && !text.Contains("id-token", StringComparison.Ordinal) && !text.Contains("attestations", StringComparison.Ordinal),
            "a write other than packages: write once, an id-token or attestations");

        // Only the three actions: no checkout, build-push, attest, SBOM or QEMU step, so nothing is built, pushed by digest or attested here.
        var used = Regex.Matches(code, @"(?m)^\s*-?\s*uses:\s*([^@\s]+)@").Select(m => m.Groups[1].Value).ToArray();
        Require(used.Order(StringComparer.Ordinal).SequenceEqual(ReleaserActions.Order(StringComparer.Ordinal)), $"the actions are not exactly {string.Join(", ", ReleaserActions)}");

        var lines = text.Split('\n');
        var secretLines = lines.Select((l, i) => (l, i)).Where(x => SecretReference.IsMatch(x.l)).ToArray();
        Require(secretLines.Length == 1 && secretLines[0].l == "          password: ${{ secrets.GITHUB_TOKEN }}"
                && lines.Take(secretLines[0].i).Last(l => Regex.IsMatch(l, @"^\s*-?\s*uses:")).Contains("uses: docker/login-action@", StringComparison.Ordinal),
            "a secret or token other than secrets.GITHUB_TOKEN once, as the docker/login-action password");

        Require(text.Contains($"    env:\n      IMAGE: {CoreImage}\n", StringComparison.Ordinal), $"the job's IMAGE is not {CoreImage}");
        Require(Regex.Matches(code, @"ghcr\.io/").Count == 1, "an image name other than IMAGE's (ghcr.io/ more than once)");
        Require(Regex.Matches(code, @"(?m)^\s*-?\s*IMAGE\s*:").Count == 1, "IMAGE is set more than once (a step's env: can override the job's)");

        // A run step holds no ${{ }}: each value reaches it through env, as a quoted variable.
        var walk = WalkSteps(workflow);
        Require(walk.Error is null && !walk.Steps.Any(s => Get(s, "run") is YamlScalarNode r && r.Value?.Contains("${{", StringComparison.Ordinal) != false),
            "a run step holds an expression (${{ }}); pass it through env");

        // Nothing is built, pushed, signed or attested: the one write to the registry is imagetools create, after the checks.
        Require(!Regex.IsMatch(code, @"\bdocker\s+(image\s+)?(push|build|tag|load|save|import|commit)\b|\bdocker\s+buildx\s+(build|bake)\b|\bbuildctl\b|\bkaniko\b"), "a docker build, push or tag");
        Require(!Regex.IsMatch(code, @"\b(crane|oras|skopeo|regctl)\b"), "another registry tool (crane, oras, skopeo or regctl)");
        Require(!Regex.IsMatch(code, @"push-by-digest|(?m)^\s+push: true|\bsubject-(name|digest|path)\b|\bsbom-path\b"), "a build, a push or an attestation input");
        Require(Regex.Matches(code, @"\bcosign\s+\S+").Count == 1 && Regex.Matches(code, @"\bcosign\s+verify\b").Count == 1, "a cosign command other than the one verify (no sign, attest or sign-blob)");
        Require(Regex.Matches(code, @"imagetools\s+create").Count == 1, "imagetools create more than once");
        Require(!code.Contains("continue-on-error", StringComparison.Ordinal), "continue-on-error");
        Require(!Regex.IsMatch(code, @"\|\|\s*(true|:)\b|\|\|\s*:|\|\|\s*echo\b|set \+e"), "a failed command can pass (|| true, || :, || echo or set +e)");
        Require(!Regex.IsMatch(code, @"(?m)^\s*shell:"), "a step sets its shell (the default, bash -e, is what stops a failure)");

        Require(code.Contains(ReleaseTagCheck, StringComparison.Ordinal), "the tag is not checked as exactly vX.Y.Z (the pattern)");
        Require(code.Contains("version=${BASH_REMATCH[1]}.${BASH_REMATCH[2]}.${BASH_REMATCH[3]}", StringComparison.Ordinal)
                && code.Contains("minor=${BASH_REMATCH[1]}.${BASH_REMATCH[2]}", StringComparison.Ordinal), "the version and minor are not taken from the checked tag's parts");
        Require(code.Contains("docker buildx imagetools inspect --format '{{json .Manifest}}' \"${IMAGE}:sha-${GITHUB_SHA}\" | jq -r .digest", StringComparison.Ordinal),
            "the source is not the image main built for this commit (sha-<commit>)");
        Require(Regex.Matches(code, @"(?m)^\s+DIGEST: \$\{\{ steps\.source\.outputs\.digest \}\}$").Count == 3 && Regex.Matches(code, @"(?m)^\s*-?\s*DIGEST\s*:").Count == 3,
            "DIGEST is not the source step's digest in each step that uses it");

        Require(Regex.IsMatch(code, @"cosign verify \\\n(?:\s+--[^\n]*\\\n){3}\s+""\$\{IMAGE\}@\$\{d\}"" > /dev/null\n"), "the verify is not the whole command, ending > /dev/null");
        Require(Regex.Matches(code, @"--certificate-github-workflow-sha ""\$\{GITHUB_SHA\}"" \\\n").Count == 1, "the verify does not demand the signature is for this commit (--certificate-github-workflow-sha ${GITHUB_SHA})");
        Require(code.Contains("[\"org.opencontainers.image.revision\"]", StringComparison.Ordinal) && code.Contains("if [[ \"${revision}\" != \"${GITHUB_SHA}\" ]]; then", StringComparison.Ordinal),
            "each platform image's revision label is not checked against this commit");
        Require(!Regex.IsMatch(code, @"--insecure|--allow-insecure|--allow-http|--private-infrastructure|\bSKIP\b"), "the verify is weakened (an --insecure, --allow or --private-infrastructure flag)");
        Require(code.Contains("for d in \"${DIGEST}\" ${platforms}; do", StringComparison.Ordinal), "the verify is not of the index and each platform image");
        Require(code.Contains($"--certificate-identity \"{SignerTemplate}\"", StringComparison.Ordinal), $"the verify does not demand {SignerTemplate}");
        Require(code.Contains($"--certificate-oidc-issuer \"{Issuer}\"", StringComparison.Ordinal), $"the verify does not demand the issuer {Issuer}");
        Require(Regex.Matches(code, @"--certificate-identity\b").Count == 1 && Regex.Matches(code, @"--certificate-oidc-issuer\b").Count == 1
                && !Regex.IsMatch(code, @"--certificate-(identity|oidc-issuer)-regexp"), "the verify's identity or issuer is given twice, or as a pattern (-regexp)");

        Require(code.Contains("docker buildx imagetools create \"${args[@]}\" \"${IMAGE}@${DIGEST}\"", StringComparison.Ordinal), "the one imagetools create is not of the tags that move, on the source digest");
        Require(code.Contains("for tag in \"${tags[@]}\"; do\n            got=", StringComparison.Ordinal), "not every tag moved is checked");
        Require(code.Contains("if [[ \"${got}\" != \"${DIGEST}\" ]]; then", StringComparison.Ordinal)
                && code.Contains("not the signed ${DIGEST}\" >&2; exit 1; fi\n            echo \"${IMAGE}:${tag} is ${DIGEST}\"", StringComparison.Ordinal),
            "the tags are not checked against the signed digest, failing on a difference");

        // Whole scripts and env, by step id: the same text as ReleaserScripts, character for character, and nothing else on the step.
        if (walk.Error is null)
        {
            var byId = walk.Steps.Select(st => (Id: (Get(st, "id") as YamlScalarNode)?.Value, Step: st)).Where(x => x.Id is not null).ToDictionary(x => x.Id!, x => x.Step);
            foreach (var (id, env, run) in ReleaserScripts)
            {
                if (!byId.TryGetValue(id, out var step)) { found.Add($"no step with the id {id}"); continue; }
                Require(step.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value).Order(StringComparer.Ordinal)
                            .SequenceEqual(new[] { "id", "name", "run" }.Concat(env.Count > 0 ? new[] { "env" } : Array.Empty<string>()).Order(StringComparer.Ordinal)),
                    $"the {id} step has keys other than id, name, run and its env");
                Require((Get(step, "run") as YamlScalarNode)?.Value?.Replace("\r\n", "\n") == run + "\n", $"the {id} step's script is not exactly the pinned one");
                var actual = Get(step, "env") is YamlMappingNode m ? m.Children.ToDictionary(kv => (kv.Key as YamlScalarNode)?.Value ?? "", kv => (kv.Value as YamlScalarNode)?.Value ?? "") : [];
                Require(actual.Count == env.Count && env.All(kv => actual.GetValueOrDefault(kv.Key) == kv.Value), $"the {id} step's env is not exactly the pinned one");
            }
        }
        else found.Add(walk.Error);

        string[] order = ["id: version", "uses: docker/login-action@", "id: source", "cosign verify", "imagetools create", "name: Summary"];
        var at = order.Select(s => code.IndexOf(s, StringComparison.Ordinal)).ToArray();
        Require(at.All(i => i >= 0) && at.Zip(at.Skip(1)).All(p => p.First < p.Second),
            "the steps are not in order: check the tag, log in, find the digest, verify the signature, retag, summary");
        return found;
    }

    [Fact]   // mutations: a build or push step; cosign sign or attest; id-token: write; a second imagetools create; the guard dropped; the verify by
             // -regexp or another identity; latest not checked against the digest; the tag pattern loosened (each is a case in the self-test below)
    public void The_core_release_retags_the_signed_main_image_and_builds_nothing() =>
        Assert.Empty(ReleaserProblems(Workflows().Single(w => w.Name == Releaser).Text));

    [Fact]
    public void The_release_tag_check_takes_only_vX_Y_Z()
    {
        var text = Workflows().Single(w => w.Name == Releaser).Text.Replace("\r\n", "\n");
        var pattern = new Regex(@"=~ (\^refs/tags/v\S+\$) \]\]").Match(text).Groups[1].Value;
        Assert.NotEmpty(pattern);
        var accepts = new Regex(pattern, RegexOptions.CultureInvariant);
        foreach (var ok in new[] { "v0.0.0", "v0.1.0", "v1.2.3", "v10.20.30", "v1.0.100" })
            Assert.Matches(accepts, "refs/tags/" + ok);
        foreach (var bad in new[] { "v1.2", "v1", "v01.2.3", "v1.02.3", "v1.2.03", "v1.2.3-rc1", "v1.2.3+build", "v1.2.3.4", "v1.2.3/x", "v1.2.3 ", "V1.2.3", "1.2.3", "v1.2.x", "v-1.2.3", "v1..3", "vx.y.z" })
            Assert.DoesNotMatch(accepts, "refs/tags/" + bad);
        foreach (var bad in new[] { "refs/heads/v1.2.3", "refs/tags/x/v1.2.3", "v1.2.3", "refs/tags/refs/tags/v1.2.3", "xrefs/tags/v1.2.3" })
            Assert.DoesNotMatch(accepts, bad);
    }

    [Fact]
    public void The_release_check_catches_each_way_to_build_sign_or_name_an_unchecked_image()
    {
        var text = Workflows().Single(w => w.Name == Releaser).Text.Replace("\r\n", "\n");
        Assert.Empty(ReleaserProblems(text));
        void Catches(string from, string to, string expect) => CatchesIn(ReleaserProblems, text, from, to, expect);
        const string Buildx = "      - uses: docker/setup-buildx-action@";

        // A build or a push.
        Catches(Buildx, "      - uses: docker/build-push-action@c3c9e263c25d99ce0380d002d59b67737d91b0dc # v7.4.0\n        with:\n          context: dotnet\n          push: true\n" + Buildx,
            "the actions are not exactly");
        Catches(Buildx, "      - run: docker buildx build --push --tag \"${IMAGE}:x\" dotnet\n" + Buildx, "a docker build, push or tag");
        Catches(Buildx, "      - run: docker build -t x dotnet\n" + Buildx, "a docker build, push or tag");
        Catches(Buildx, "      - run: docker push \"${IMAGE}:x\"\n" + Buildx, "a docker build, push or tag");
        Catches(Buildx, "      - run: crane copy a b\n" + Buildx, "another registry tool");
        Catches(Buildx, "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n" + Buildx, "the actions are not exactly");
        // A signature or an attestation made here.
        const string Echo = "            echo \"${IMAGE}:${tag} is ${DIGEST}\"\n";
        Catches(Echo, Echo + "          cosign sign --yes \"${IMAGE}@${DIGEST}\"\n", "a cosign command other than");
        Catches(Echo, Echo + "          cosign attest --yes x\n", "a cosign command other than");
        Catches("      - name: Summary\n", "      - uses: actions/attest@1e69f48acb82d1966a394da916b4c1698aa569d6 # v4.2.2\n        with:\n          subject-name: x\n      - name: Summary\n",
            "the actions are not exactly");
        // A wider token.
        Catches("      packages: write\n", "      packages: write\n      id-token: write\n", "the job's permissions");
        Catches("      packages: write\n", "      packages: write\n      attestations: write\n", "the job's permissions");
        Catches("permissions:\n  contents: read\n", "permissions:\n  contents: read\n  packages: write\n", "the top-level permissions");
        Catches("      contents: read\n      packages: write\n", "      contents: write\n      packages: write\n", "the job's permissions");
        // A second imagetools create, before or after the checks.
        const string Retag = "          docker buildx imagetools create \"${args[@]}\" \"${IMAGE}@${DIGEST}\"\n";
        Catches(Retag, Retag + "          docker buildx imagetools create --tag \"${IMAGE}:next\" \"${IMAGE}@${DIGEST}\"\n", "imagetools create more than once");
        Catches("      - uses: sigstore/cosign-installer@", "      - run: docker buildx imagetools create --tag \"${IMAGE}:latest\" \"${IMAGE}:main\"\n      - uses: sigstore/cosign-installer@",
            "imagetools create more than once");
        Catches(Retag, Retag.Replace("@${DIGEST}", ":main"), "the one imagetools create is not of the tags that move");
        Catches(Retag, Retag.Replace("\"${args[@]}\" ", "--tag \"${IMAGE}:latest\" "), "the one imagetools create is not of the tags that move");
        // The guard and the triggers.
        Catches(ReleaseGuard, ReleaseGuard + " || github.event_name == 'workflow_dispatch'", "the job's guard");
        Catches(ReleaseGuard, "if: github.repository == 'Packmoat/packmoat'", "the job's guard");
        Catches("    " + ReleaseGuard + "\n", "", "not exactly one if: line");
        Catches("      - name: Summary\n", "      - if: always()\n        name: Summary\n", "not exactly one if: line");
        Catches("    tags: ['v*.*.*']\n", "    tags: ['v*']\n", "the triggers are not exactly");
        Catches("    tags: ['v*.*.*']\n", "    tags: ['v*.*.*']\n  pull_request:\n", "the triggers");
        Catches("    tags: ['v*.*.*']\n", "    tags: ['v*.*.*']\n  workflow_dispatch:\n", "the triggers");
        Catches("jobs:\n", "jobs:\n  second:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo hi\n", "not exactly one job");
        // The signature check: by pattern, another identity or issuer, or let through.
        Catches("--certificate-identity \"", "--certificate-identity-regexp \"", "the verify does not demand");
        Catches("core-image.yml@refs/heads/main\" \\\n", "core-release.yml@refs/tags/v0.1.0\" \\\n", "the verify does not demand");
        Catches("core-image.yml@refs/heads/main\" \\\n", "core-image.yml@refs/heads/main\" \\\n              --certificate-identity-regexp \".*\" \\\n", "as a pattern");
        Catches("--certificate-oidc-issuer \"https://token.actions.githubusercontent.com\"", "--certificate-oidc-issuer-regexp \".*\"", "the verify does not demand the issuer");
        Catches("> /dev/null\n", "> /dev/null || true\n", "a failed command can pass");
        Catches("for d in \"${DIGEST}\" ${platforms}; do", "for d in \"${DIGEST}\"; do", "the verify is not of the index and each platform");
        // Latest, or a tag, named without the digest check.
        Catches("          for tag in \"${tags[@]}\"; do\n            got=", "          for tag in \"${VERSION}\"; do\n            got=", "not every tag moved is checked");
        Catches("          for tag in \"${tags[@]}\"; do\n            got=", "          for tag in \"${tags[@]:0:1}\"; do\n            got=", "not every tag moved is checked");
        Catches("if [[ \"${got}\" != \"${DIGEST}\" ]]; then", "if [[ \"${got}\" == \"\" ]]; then", "the tags are not checked against the signed digest");
        Catches("not the signed ${DIGEST}\" >&2; exit 1; fi", "not the signed ${DIGEST}\" >&2; fi", "the tags are not checked against the signed digest");
        // The tag pattern loosened or dropped.
        Catches("(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$", "[0-9]+\\.[0-9]+\\.[0-9]+", "the tag is not checked as exactly vX.Y.Z");
        Catches("^refs/tags/v(0|[1-9][0-9]*)", "refs/tags/v(0|[1-9][0-9]*)", "the tag is not checked as exactly vX.Y.Z");
        Catches("\\.(0|[1-9][0-9]*)$ ]]", "\\.(0|[1-9][0-9]*) ]]", "the tag is not checked as exactly vX.Y.Z");
        Catches("\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$", "\\.(0|[1-9][0-9]*)(-[a-z0-9]+)?$", "the tag is not checked as exactly vX.Y.Z");
        // The source, the image name, the secret, expressions in code.
        Catches("\"${IMAGE}:sha-${GITHUB_SHA}\" | jq", "\"${IMAGE}:main\" | jq", "the source is not the image main built");
        Catches("          DIGEST: ${{ steps.source.outputs.digest }}\n        run: |\n          set -euo pipefail\n          platforms=", "          DIGEST: sha256:0\n        run: |\n          set -euo pipefail\n          platforms=",
            "DIGEST is not the source step's digest");
        Catches($"IMAGE: {CoreImage}\n", "IMAGE: ghcr.io/${{ github.repository_owner }}/packmoat-core\n", "the job's IMAGE is not");
        Catches("      - name: Summary\n", "      - name: Summary\n        env:\n          X: ${{ secrets.NPM_TOKEN }}\n", "a secret or token");
        Catches("      - name: Summary\n", "      - name: Summary\n        env:\n          X: ${{ github.token }}\n", "a secret or token");
        Catches("          echo \"version=", "          echo \"${{ github.ref }}\" > /dev/null\n          echo \"version=", "a run step holds an expression");
        Catches("    timeout-minutes: 15\n", "    timeout-minutes: 15\n    continue-on-error: true\n", "continue-on-error");
        Catches(Buildx, "      - run: echo hi\n        shell: bash {0}\n" + Buildx, "a step sets its shell");
        // Whole scripts: the seven lines a review found that the other checks did not foresee, and the signature's commit and the label.
        const string Pinned = "script is not exactly the pinned one";
        Catches("          for p in ${platforms}; do\n", "          platforms=\"\"\n          for p in ${platforms}; do\n", Pinned);
        Catches("              --certificate-github-workflow-sha \"${GITHUB_SHA}\" \\\n", "              --certificate-github-workflow-sha \"${GITHUB_SHA}\" \\\n              --insecure-ignore-tlog=true --insecure-ignore-sct=true \\\n", Pinned);
        Catches("          echo \"digest=${digest}\" >> \"$GITHUB_OUTPUT\"\n",
            "          digest=\"$(docker buildx imagetools inspect --format '{{json .Manifest}}' \"${IMAGE}:main\" | jq -r .digest)\"\n          echo \"digest=${digest}\" >> \"$GITHUB_OUTPUT\"\n", Pinned);
        Catches("            echo \"${GITHUB_REF} is not a release tag (vX.Y.Z)\" >&2\n            exit 1\n", "            echo \"${GITHUB_REF} is not a release tag (vX.Y.Z)\" >&2\n", Pinned);
        Catches("            cosign verify \\\n", "            [[ -n \"${SKIP:-}\" ]] || cosign verify \\\n", Pinned);
        Catches("            echo \"verified ${IMAGE}@${d}\"\n", "            echo \"verified ${IMAGE}@${d}\"; break\n", Pinned);
        Catches("          echo \"minor=${BASH_REMATCH[1]}.${BASH_REMATCH[2]}\" >> \"$GITHUB_OUTPUT\"\n",
            "          echo \"minor=${BASH_REMATCH[1]}.${BASH_REMATCH[2]}\" >> \"$GITHUB_OUTPUT\"\n          echo \"version=${GITHUB_REF_NAME}\" >> \"$GITHUB_OUTPUT\"\n", Pinned);
        Catches("              --certificate-github-workflow-sha \"${GITHUB_SHA}\" \\\n", "", "does not demand the signature is for this commit");
        Catches("              --certificate-github-workflow-sha \"${GITHUB_SHA}\" \\\n", "              --certificate-github-workflow-sha \"${GITHUB_REF}\" \\\n", "does not demand the signature is for this commit");
        Catches("            if [[ \"${revision}\" != \"${GITHUB_SHA}\" ]]; then echo \"${IMAGE}@${p} is revision ${revision}, not ${GITHUB_SHA}\" >&2; exit 1; fi\n", "",
            "revision label is not checked");
        Catches("          set -euo pipefail\n          platforms=", "          platforms=", Pinned);
        Catches("            if [[ ! \"${p}\" =~ ^sha256:[0-9a-f]{64}$ ]]; then echo \"not an image digest: ${p}\" >&2; exit 1; fi\n", "", Pinned);
        // The tags that move.
        Catches("sort -V)", "sort)", Pinned);
        Catches("grep -E \"^${MINOR//./\\\\.}", "grep -E \"${MINOR//./\\\\.}", Pinned);
        Catches("          if [[ \"${versions[${#versions[@]}-1]}\" == \"${VERSION}\" ]]; then tags+=(latest); fi\n", "          tags+=(latest)\n", Pinned);
        Catches("            if [[ \"${existing}\" != \"${DIGEST}\" ]]; then echo \"${IMAGE}:${VERSION} already names ${existing}, not ${DIGEST}: a release tag is never moved\" >&2; exit 1; fi\n", "", Pinned);
        Catches("git ls-remote --tags --refs", "git ls-remote --tags", Pinned);
        // The order: a step moved ahead of the tag check.
        var reordered = text.Replace("      - name: Check the tag is a release version", "      - name: Summary\n        run: echo hi\n      - name: Check the tag is a release version");
        Assert.Contains(ReleaserProblems(reordered), p => p.StartsWith("the steps are not in order", StringComparison.Ordinal));
    }

    private const string RetagDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    /// <summary>What one run of a workflow's tag step did: its exit code, its output, and the tags it moved (without the image name).</summary>
    private sealed record RetagRun(int Code, string Output, string[] Moved);

    /// <summary>
    /// Runs the real script of the step with the id <c>tag</c> under bash, as Actions does (<c>bash -e</c>), with <c>docker</c> and <c>git</c> replaced
    /// by stubs: <c>git ls-remote</c> lists <paramref name="remoteTags"/>; <c>docker buildx imagetools inspect</c> answers from a table of
    /// <paramref name="existing"/> tags (and a tag it just created), and says "not found" for any other; <c>imagetools create</c> adds its
    /// tags to the table, unless <paramref name="createFails"/> (a create that moved nothing). Nothing reaches a network.
    /// </summary>
    private static RetagRun RunRetag(string workflow, string version, string minor, string[] remoteTags, IDictionary<string, string>? existing = null, bool createFails = false)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("the tag step is a bash script: run this check on Linux or macOS");
        var step = WalkSteps(workflow).Steps.Single(s => (Get(s, "id") as YamlScalarNode)?.Value == "tag");
        var script = ((YamlScalarNode)Get(step, "run")!).Value!;
        var dir = Directory.CreateTempSubdirectory("packmoat-retag-").FullName;
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(dir, "bin")).FullName;
            File.WriteAllText(Path.Combine(dir, "script.sh"), script);
            File.WriteAllLines(Path.Combine(dir, "refs.txt"), (existing ?? new Dictionary<string, string>()).Select(kv => $"{CoreImage}:{kv.Key} {kv.Value}"));
            File.WriteAllLines(Path.Combine(dir, "tags.txt"), remoteTags.Select(t => $"0123456789abcdef0123456789abcdef01234567\trefs/tags/{t}"));
            File.WriteAllText(Path.Combine(dir, "created.txt"), "");
            File.WriteAllText(Path.Combine(bin, "docker"), """
                #!/bin/sh
                [ "$1 $2" = "buildx imagetools" ] || { echo "unexpected: docker $*" >&2; exit 2; }
                case "$3" in
                  inspect)
                    d="$(awk -v r="$6" '$1 == r { d = $2 } END { print d }' "$STUB/refs.txt")"
                    if [ -z "$d" ]; then echo "ERROR: $6: not found" >&2; exit 1; fi
                    echo "{\"digest\":\"$d\"}" ;;
                  create)
                    shift 3; tags=""; src=""
                    while [ $# -gt 0 ]; do
                      case "$1" in --tag) tags="$tags $2"; shift 2 ;; *) src="$1"; shift ;; esac
                    done
                    echo "$tags" >> "$STUB/created.txt"
                    [ -n "$STUB_CREATE_FAILS" ] || for t in $tags; do echo "$t ${src#*@}" >> "$STUB/refs.txt"; done ;;
                  *) echo "unexpected: docker $*" >&2; exit 2 ;;
                esac

                """.Replace("\r", ""));
            File.WriteAllText(Path.Combine(bin, "git"), """
                #!/bin/sh
                case "$*" in
                  "ls-remote --tags --refs https://github.com/Packmoat/packmoat.git v*") cat "$STUB/tags.txt" ;;
                  *) echo "unexpected: git $*" >&2; exit 2 ;;
                esac

                """.Replace("\r", ""));
            foreach (var tool in new[] { "docker", "git" }) File.SetUnixFileMode(Path.Combine(bin, tool), (UnixFileMode)Convert.ToInt32("755", 8));

            var start = new System.Diagnostics.ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(Path.Combine(dir, "script.sh"));
            start.Environment["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH");
            start.Environment["STUB"] = dir;
            start.Environment["STUB_CREATE_FAILS"] = createFails ? "1" : "";
            start.Environment["IMAGE"] = CoreImage;
            start.Environment["DIGEST"] = RetagDigest;
            start.Environment["VERSION"] = version;
            start.Environment["MINOR"] = minor;
            start.Environment["GITHUB_REPOSITORY"] = "Packmoat/packmoat";
            start.Environment["GITHUB_OUTPUT"] = Path.Combine(dir, "output.txt");
            using var process = System.Diagnostics.Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60_000)) { process.Kill(true); throw new TimeoutException("the tag step did not finish"); }
            var moved = File.ReadAllText(Path.Combine(dir, "created.txt")).Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t[(CoreImage.Length + 1)..]).ToArray();
            return new RetagRun(process.ExitCode, stdout.Result + stderr.Result, moved);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>
    /// What the real tag step does wrong, one line each, on the cases that decide which tags move: X.Y.Z always; latest only for the highest
    /// version of all (compared as versions: 0.10.0 is above 0.9.0); X.Y only for the highest of that very minor (10.1.x is not 0.1.x); tags
    /// that are not vX.Y.Z are ignored; an X.Y.Z that already names the same digest may be moved again, one that names another is refused and nothing
    /// is created; a tag not among the repository's tags, or a create that moved nothing, fails.
    /// </summary>
    internal static IReadOnlyList<string> RetagProblems(string workflow)
    {
        var found = new List<string>();
        void Moves(string what, string version, string minor, string[] remote, string[] expected, IDictionary<string, string>? existing = null)
        {
            var run = RunRetag(workflow, version, minor, remote, existing);
            if (run.Code != 0) found.Add($"{what}: failed ({run.Code}): {run.Output.Trim()}");
            else if (!run.Moved.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
                found.Add($"{what}: moved {string.Join(", ", run.Moved)}, not {string.Join(", ", expected)}");
        }
        void Refuses(string what, string version, string minor, string[] remote, IDictionary<string, string>? existing = null, bool createFails = false)
        {
            var run = RunRetag(workflow, version, minor, remote, existing, createFails);
            if (run.Code == 0) found.Add($"{what}: not refused");
            if (!createFails && run.Moved.Length > 0) found.Add($"{what}: moved {string.Join(", ", run.Moved)} though refused");
        }
        Moves("the first release", "0.1.0", "0.1", ["v0.1.0"], ["0.1.0", "0.1", "latest"]);
        Moves("a backport after a newer minor", "0.1.5", "0.1", ["v0.1.0", "v0.1.5", "v0.2.0"], ["0.1.5", "0.1"]);
        Moves("an older patch after a newer one", "0.1.0", "0.1", ["v0.1.0", "v0.1.5"], ["0.1.0"]);
        Moves("v10.1.x is not v0.1.x", "0.1.2", "0.1", ["v0.1.2", "v10.1.9"], ["0.1.2", "0.1"]);
        Moves("v0.1.x is not v10.1.x", "10.1.9", "10.1", ["v0.1.2", "v10.1.9"], ["10.1.9", "10.1", "latest"]);
        Moves("0.10.0 is above 0.9.0", "0.10.0", "0.10", ["v0.9.0", "v0.10.0"], ["0.10.0", "0.10", "latest"]);
        Moves("tags that are not vX.Y.Z", "0.1.0", "0.1", ["v0.1.0", "v9.9.9-rc1", "v1.2", "v01.2.3", "v0.1.0.1"], ["0.1.0", "0.1", "latest"]);
        Moves("a second run on the same digest", "0.1.0", "0.1", ["v0.1.0"], ["0.1.0", "0.1", "latest"], new Dictionary<string, string> { ["0.1.0"] = RetagDigest });
        Refuses("an X.Y.Z that names another digest", "0.1.0", "0.1", ["v0.1.0"], new Dictionary<string, string> { ["0.1.0"] = OtherDigest });
        Refuses("a version that is not among the tags", "0.1.0", "0.1", ["v0.1.1"]);
        Refuses("no tags at all", "0.1.0", "0.1", []);
        Refuses("a create that moved nothing", "0.1.0", "0.1", ["v0.1.0"], createFails: true);
        return found;
    }

    [Fact]   // mutations: sort -V as sort; the X.Y match unanchored; latest always; the refusal of an X.Y.Z at another digest dropped (each is a case below)
    public void The_release_tags_move_only_forwards_and_never_an_existing_version() =>
        Assert.Empty(RetagProblems(Workflows().Single(w => w.Name == Releaser).Text));

    [Fact]
    public void The_retag_check_catches_a_step_that_moves_the_wrong_tags()
    {
        var text = Workflows().Single(w => w.Name == Releaser).Text.Replace("\r\n", "\n");
        void Catches(string from, string to, string expect) => CatchesIn(RetagProblems, text, from, to, expect);
        Catches("sort -V)", "sort)", "0.10.0 is above 0.9.0");
        Catches("grep -E \"^${MINOR//./\\\\.}", "grep -E \"${MINOR//./\\\\.}", "v10.1.x is not v0.1.x");
        Catches("if [[ \"${versions[${#versions[@]}-1]}\" == \"${VERSION}\" ]]; then tags+=(latest); fi\n", "tags+=(latest)\n", "a backport after a newer minor");
        Catches("if [[ \"${minor_highest}\" == \"${VERSION}\" ]]; then tags+=(\"${MINOR}\"); fi\n", "tags+=(\"${MINOR}\")\n", "an older patch after a newer one");
        Catches("            if [[ \"${existing}\" != \"${DIGEST}\" ]]; then echo \"${IMAGE}:${VERSION} already names ${existing}, not ${DIGEST}: a release tag is never moved\" >&2; exit 1; fi\n", "",
            "an X.Y.Z that names another digest");
        Catches("          if [[ \" ${versions[*]} \" != *\" ${VERSION} \"* ]]; then echo \"${VERSION} is not among the release tags of ${GITHUB_REPOSITORY}\" >&2; exit 1; fi\n", "",
            "a version that is not among the tags");
        Catches("got=\"$(docker buildx imagetools inspect --format '{{json .Manifest}}' \"${IMAGE}:${tag}\" | jq -r .digest)\"", "got=\"${DIGEST}\"", "a create that moved nothing");
        Catches("grep -E '^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$' | sort -V", "sort -V", "tags that are not vX.Y.Z");
    }

    [Fact]   // mutations: the guide's signer in lower case (cosign compares it exactly); the guide's image under <owner>; the image name changed
             // in the Kubernetes guide
    public void The_deploy_guides_name_the_published_image_and_its_signer()
    {
        var workflow = Workflows().Single(w => w.Name == Publisher).Text;
        var repository = Regex.Match(PublishGuard, "github.repository == '([^']+)'").Groups[1].Value;
        Assert.Contains($"IMAGE: {CoreImage}", workflow);
        Assert.Contains(SignerTemplate, workflow);
        var signer = SignerTemplate.Replace("${GITHUB_REPOSITORY}", repository, StringComparison.Ordinal);

        // Every doc: each cosign identity is the signer, and the single-server guide, which shows the check, has at least one.
        var docs = SelfHostingDocTests.MarkdownFiles(CoreRoot());
        var identities = docs.SelectMany(d => Regex.Matches(File.ReadAllText(Path.Combine(CoreRoot(), d)), @"--certificate-identity\s+(\S+)").Select(m => (Doc: d, Identity: m.Groups[1].Value))).ToArray();
        Assert.Contains(identities, x => x.Doc == "docs/deploy/single-server.md");
        Assert.All(identities, x => Assert.Equal(signer, x.Identity));
        // Every doc and the Helm chart (its values, its refusal message and the restore pod) name the published image and no other; the
        // two guides that run it, and the chart, must name it.
        static string[] Images(string text) => Regex.Matches(text, @"ghcr\.io/[^\s`:@,""')]+").Select(m => m.Value).ToArray();
        foreach (var file in new[] { "docs/deploy/single-server.md", "docs/deploy/kubernetes.md", "deploy/helm/packmoat/values.yaml",
                     "deploy/helm/packmoat/templates/_helpers.tpl", "deploy/helm/restore-pod.yaml" })
            Assert.True(Images(File.ReadAllText(Path.Combine(CoreRoot(), file))).Length > 0, $"{file} names no ghcr.io image");
        foreach (var file in docs.Concat(["deploy/helm/packmoat/values.yaml", "deploy/helm/packmoat/templates/_helpers.tpl", "deploy/helm/restore-pod.yaml"]))
            Assert.All(Images(File.ReadAllText(Path.Combine(CoreRoot(), file))), i => Assert.True(i == CoreImage, $"{file} names {i}, not {CoreImage}"));
    }

    [Fact]   // mutations: --strict dropped; --redact dropped; fetch-depth: 0 removed; || true after the hash check; set -- in the script;
             // continue-on-error in gitleaks.yml; the cache written before the check; the check skipped on a cache hit; the tool run from the cache
    public void The_secret_scan_runs_a_pinned_checked_release_over_the_whole_history_and_never_prints_a_secret()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "gitleaks.sh")).Replace("\r\n", "\n");
        Assert.Matches(@"(?m)^version=\d+\.\d+\.\d+$", script);
        Assert.Matches(@"(?m)^sha256=[0-9a-f]{64}$", script);
        Assert.Matches(@"(?m)^set -euo pipefail$", script);
        AssertCurlsUnderStrictMode(script, 1);
        Assert.Matches(@"(?m)^\s*curl -fsSL " + RetryFlags + @" -o ""\$dir/gitleaks\.tar\.gz"" \\$", script);
        AssertToolCacheOnlyAfterTheCheck(script, "gitleaks");
        // The whole line: nothing after the check (|| true, ; true, & ...) can let a wrong download through.
        Assert.Matches(@"(?m)^echo ""\$\{sha256\}  \$dir/gitleaks\.tar\.gz"" \| sha256sum --check --strict -$", script);
        Assert.Matches(@"(?m)^""\$dir/gitleaks"" ""\$@"" --redact --no-banner$", script);
        // Nothing may swallow a failure or change the arguments before they reach gitleaks (set -- x, shift, args=...).
        Assert.DoesNotMatch(@"\|\||set\s+\+e|(?m)^\s*(set\s+--?(\s|$)|shift\b)", script);

        var workflow = Workflows().Single(w => w.Name == "gitleaks.yml").Text.Replace("\r\n", "\n");
        Assert.Contains("          fetch-depth: 0\n", workflow);
        Assert.Contains("          persist-credentials: false\n", workflow);
        Assert.Matches(@"(?m)^\s+run: \.github/scripts/gitleaks\.sh git \.$", workflow);
        var code = Regex.Replace(workflow, @"(?m)^\s*#.*$", "");
        Assert.DoesNotContain("continue-on-error", code);
        Assert.DoesNotMatch(@"\|\||set\s+\+e", code);
    }

    // Nothing may swallow a tool's exit status: no || (so no || true), no set +e, no set -- / shift (which could add a flag such as
    // --no-exit-codes), and the trap is exactly the cleanup, with no exit 0.
    private static void AssertNothingSwallowsTheExit(string script, string toolLine)
    {
        Assert.DoesNotMatch(@"\|\||set\s+\+e|(?m)^\s*(set\s+--?(\s|$)|shift\b)", script);
        Assert.Matches(@"(?m)^trap 'rm -rf ""\$dir""' EXIT$", script);
        Assert.Single(Regex.Matches(script, @"(?m)^\s*trap\b"));
        // No early exit or exec, and the tool line is the last line, so its status is the script's.
        Assert.DoesNotMatch(@"(?m)^\s*(exit|exec)\b", script);
        Assert.Equal(toolLine, script.Split('\n').Last(l => l.Trim().Length > 0));
    }

    // A busy release host answers 5xx for a while: the downloads wait it out (and retry on any error), for at most two minutes.
    private const string RetryFlags = @"--retry 6 --retry-all-errors --retry-max-time 120";

    // The optional download cache (PACKMOAT_TOOL_CACHE): a cached file is copied into $dir and checked like a download (the check line sits
    // at column 0, outside any if/else, so it always runs); it is copied into the cache only after that line; the tool and tar read $dir only.
    private static void AssertToolCacheOnlyAfterTheCheck(string script, string tool)
    {
        Assert.Matches(@"(?m)^cache=""\$\{PACKMOAT_TOOL_CACHE:-\}""$", script);
        Assert.Matches(@"(?m)^cached=""\$cache/" + tool + @"_\$\{version\}_\$\{sha256\}\.tar\.gz""$", script);
        var check = Regex.Match(script, @"(?m)^echo ""\$\{sha256\}  \$dir/" + tool + @"\.tar\.gz"" \| sha256sum --check --strict -$");
        Assert.True(check.Success, "the sha256 check line is not at column 0");
        var read = Regex.Matches(script, @"(?m)^\s*cp ""\$cached"" ""\$dir/" + tool + @"\.tar\.gz""$");
        Assert.Single(read);
        Assert.True(read[0].Index < check.Index, "the cached file must be copied in before the check");
        var write = Regex.Matches(script, @"(?m)^\s*cp\b.*""\$cached""\s*$").Where(m => !m.Value.Contains("cp \"$cached\"")).ToArray();
        Assert.Single(write);
        Assert.Matches(@"^\s*cp ""\$dir/" + tool + @"\.tar\.gz"" ""\$cached""$", write[0].Value);
        Assert.True(write[0].Index > check.Index, "the cache may be written only after the sha256 check");
        Assert.Single(Regex.Matches(script, @"(?m)^\s*mkdir\b"));
        // Every whole line that names the cache (comments aside) (by $cache or $PACKMOAT_TOOL_CACHE) is one of these seven, in this order: nothing else reads or writes the
        // cache (no one-line write, no trailing comment, no second copy), and tar and the tool read $dir.
        var users = Regex.Matches(script, @"(?m)^(?!\s*#).*\$\{?(cache|PACKMOAT_TOOL_CACHE).*$").Select(m => m.Value.Trim()).ToArray();
        Assert.Equal(
        [
            "cache=\"${PACKMOAT_TOOL_CACHE:-}\"",
            "cached=\"$cache/" + tool + "_${version}_${sha256}.tar.gz\"",
            "if [ -n \"$cache\" ] && [ -f \"$cached\" ]; then",
            "cp \"$cached\" \"$dir/" + tool + ".tar.gz\"",
            "if [ -n \"$cache\" ] && [ ! -e \"$cached\" ] && [ ! -L \"$cached\" ]; then",
            "mkdir -p \"$cache\"",
            "cp \"$dir/" + tool + ".tar.gz\" \"$cached\"",
        ], users);
        Assert.Matches(@"(?m)^tar -xzf ""\$dir/" + tool + @"\.tar\.gz"" -C ""\$dir"" " + tool + "$", script);
    }

    // Exactly this many curl commands (any indentation), and strict mode is on before the first: no extra, unchecked download.
    private static void AssertCurlsUnderStrictMode(string script, int count)
    {
        var curls = Regex.Matches(script, @"(?m)^\s*curl\b");
        Assert.Equal(count, curls.Count);
        var strict = script.IndexOf("\nset -euo pipefail\n", StringComparison.Ordinal);
        Assert.True(strict >= 0 && strict < curls[0].Index, "set -euo pipefail must come before the first curl");
    }

    [Fact]   // mutations: --retry 3; --retry-all-errors removed; || true after the hash check; the check indented inside an if;
             // the cache written before the check; the check skipped on a cache hit; the tool run from the cache
    public void The_workflow_linter_runs_a_pinned_checked_release_and_retries_its_download()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "actionlint.sh")).Replace("\r\n", "\n");
        Assert.Matches(@"(?m)^version=\d+\.\d+\.\d+$", script);
        Assert.Matches(@"(?m)^sha256=[0-9a-f]{64}$", script);
        Assert.Matches(@"(?m)^set -euo pipefail$", script);
        AssertCurlsUnderStrictMode(script, 1);
        Assert.Matches(@"(?m)^\s*curl -fsSL " + RetryFlags + @" -o ""\$dir/actionlint\.tar\.gz"" \\$", script);
        AssertToolCacheOnlyAfterTheCheck(script, "actionlint");
        Assert.Matches(@"(?m)^echo ""\$\{sha256\}  \$dir/actionlint\.tar\.gz"" \| sha256sum --check --strict -$", script);
        Assert.Matches(@"(?m)^""\$dir/actionlint"" ""\$@""$", script);
        AssertNothingSwallowsTheExit(script, "\"$dir/actionlint\" \"$@\"");
    }

    [Fact]   // mutations: --offline removed; || true after the hash check; the cache written before the check; the dotnet.yml step dropped;
             // a zizmor.yml with disable: true; an inline ignore with no reason
    public void The_workflow_security_linter_runs_a_pinned_checked_release_offline_and_in_the_required_job()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "zizmor.sh")).Replace("\r\n", "\n");
        Assert.Matches(@"(?m)^version=\d+\.\d+\.\d+$", script);
        Assert.Matches(@"(?m)^sha256=[0-9a-f]{64}$", script);
        Assert.Matches(@"(?m)^set -euo pipefail$", script);
        AssertCurlsUnderStrictMode(script, 1);
        Assert.Matches(@"(?m)^\s*curl -fsSL " + RetryFlags + @" -o ""\$dir/zizmor\.tar\.gz"" \\$", script);
        AssertToolCacheOnlyAfterTheCheck(script, "zizmor");
        Assert.Matches(@"(?m)^echo ""\$\{sha256\}  \$dir/zizmor\.tar\.gz"" \| sha256sum --check --strict -$", script);
        // No network audits (no token; the result does not depend on the network) and no config file: zizmor reads zizmor.yml from the
        // repository root (core/ here, the private root in the private CI), where it could switch an audit off.
        Assert.Matches(@"(?m)^""\$dir/zizmor"" --offline --no-config ""\$@""$", script);
        AssertNothingSwallowsTheExit(script, "\"$dir/zizmor\" --offline --no-config \"$@\"");

        // The required dotnet job runs it: a step with exactly the keys name and run (no if:, continue-on-error: or env:), this run text,
        // in a job that cannot fail softly.
        var dotnet = Workflows().Single(w => w.Name == "dotnet.yml").Text.Replace("\r\n", "\n");
        var stream = new YamlStream();
        using (var reader = new StringReader(dotnet)) stream.Load(reader);
        var jobs = (YamlMappingNode)((YamlMappingNode)stream.Documents.Single().RootNode).Children[new YamlScalarNode("jobs")];
        var job = (YamlMappingNode)jobs.Children[new YamlScalarNode("dotnet")];
        Assert.False(job.Children.ContainsKey(new YamlScalarNode("continue-on-error")), "the dotnet job must not continue on error");
        var steps = ((YamlSequenceNode)job.Children[new YamlScalarNode("steps")]).Children.OfType<YamlMappingNode>()
            .Where(s => s.Children.TryGetValue(new YamlScalarNode("run"), out var r) && r is YamlScalarNode { Value: not null } rs && rs.Value.Contains("zizmor.sh", StringComparison.Ordinal))
            .ToArray();
        var step = Assert.Single(steps);
        Assert.Equal(["name", "run"], step.Children.Keys.Select(k => ((YamlScalarNode)k).Value!).ToArray());
        Assert.Equal("shopt -s nullglob\n.github/scripts/zizmor.sh .github/workflows/*.{yml,yaml} .github/dependabot.yml\n",
            ((YamlScalarNode)step.Children[new YamlScalarNode("run")]).Value);

        // No config file that turns an audit off; an inline ignore says why, on its own line, after the audit name.
        foreach (var folder in new[] { CoreRoot(), Path.Combine(CoreRoot(), ".github") })
            foreach (var file in new[] { "zizmor.yml", "zizmor.yaml" })
                Assert.False(File.Exists(Path.Combine(folder, file)), $"{file} in {folder}");
        foreach (var (name, text) in Workflows().Append(("dependabot.yml", File.ReadAllText(DependabotFile))))
            foreach (var line in text.Replace("\r\n", "\n").Split('\n').Where(l => l.Contains("zizmor:", StringComparison.Ordinal)))
                Assert.True(Regex.IsMatch(line, @"# zizmor: ignore\[[a-z-]+(,[a-z-]+)*\] \S.{8,}$"), $"{name}: an ignore needs a reason: {line.Trim()}");
    }

    [Fact]   // mutations: --retry 3 or --retry-all-errors removed on either download in install-helm-kind.sh
    public void The_helm_and_kind_downloads_retry_like_the_other_tools()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "install-helm-kind.sh")).Replace("\r\n", "\n");
        var curls = Regex.Matches(script, @"(?m)^curl .*$").Select(m => m.Value).ToArray();
        Assert.Equal(2, curls.Length);
        AssertCurlsUnderStrictMode(script, 2);
        Assert.All(curls, c => Assert.StartsWith("curl -fsSL " + RetryFlags + " -o ", c));
    }

    [Fact]   // mutations: a second curl; --retry 3; --retry-all-errors removed; || true after the check; a fetch call with a literal or missing sha256; exit 0 before the end
    public void The_iac_tool_downloads_are_pinned_checked_and_retry_like_the_other_tools()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "install-iac-tools.sh")).Replace("\r\n", "\n");
        // One curl in the whole script: the one inside fetch(), under set -euo pipefail, with the standard retry flags.
        AssertCurlsUnderStrictMode(script, 1);
        Assert.Matches(@"(?m)^  curl -fsSL " + RetryFlags + @" -o ""\$dir/\$1"" ""\$2""$", script);
        // The check is the next line of fetch(), whole line: nothing after it can let a wrong download through.
        Assert.Matches(@"(?m)^fetch\(\) \{\n  curl [^\n]*\n  echo ""\$3  \$dir/\$1"" \| check\n\}$", script);
        Assert.Single(Regex.Matches(script, @"(?m)^\s*echo ""\$3  \$dir/\$1"" \| check"));
        // Every download goes through fetch and passes a pinned sha256 variable, never a literal.
        var calls = Regex.Matches(script, @"(?m)^[ \t]*fetch[ \t].*$").Select(m => m.Value).ToArray();
        Assert.Equal(7, calls.Length);
        Assert.All(calls, c => Assert.Matches(@"^fetch \S+ ""https://(github\.com/(opentofu/opentofu|terraform-linters/tflint|terraform-linters/tflint-ruleset-google|terraform-linters/tflint-ruleset-aws|Azure/bicep)/releases/download/|releases\.hashicorp\.com/terraform-provider-(google|aws)/)[^""]+"" ""\$\{(bicep|tofu|tflint|ruleset|google|aws|aws_ruleset)_sha256\}""$", c));
        Assert.Equal(new[] { "aws", "aws_ruleset", "bicep", "google", "ruleset", "tflint", "tofu" }, calls.Select(c => Regex.Match(c, @"\$\{(\w+)_sha256\}""$").Groups[1].Value).Order());
        // Each pinned variable is a full sha256 in both the Linux and the macOS arm of the case, and set nowhere else.
        foreach (var name in new[] { "bicep", "tofu", "tflint", "ruleset", "google", "aws", "aws_ruleset" })
            Assert.Equal(2, Regex.Matches(script, @"(?m)^    " + name + @"_sha256=[0-9a-f]{64}$").Count);
        Assert.Equal(14, Regex.Matches(script, @"(?m)^\s*\w+_sha256=").Count);
        // Nothing may swallow a failure, and the script ends on the bicep check, as for the other tools.
        AssertNothingSwallowsTheExit(script, "\"$bin/bicep\" --version");
    }

    [Fact]   // mutations: check() made a no-op, or --strict swapped for --ignore-missing; a download that skips fetch (tar of <(curl ...), wget, a second helper function);
             // [[ ... ]] && exit 0; tflint --init; a different platform arm or a catch-all *) arm; google.zip unpacked by another tool; a fetch URL from another host
    public void The_iac_script_has_one_checked_way_to_download_and_nothing_else_runs()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "install-iac-tools.sh")).Replace("\r\n", "\n");
        var code = Regex.Replace(script, @"(?m)^[ \t]*#.*$", "");

        // check() is the real sha256 check, the only definition, and the only one of the two functions besides fetch().
        const string check = "check() { if command -v sha256sum > /dev/null; then sha256sum --check --strict -; else shasum -a 256 --check --strict -; fi; }";
        Assert.Single(Regex.Matches(code, @"(?m)^check\(\)"));
        Assert.Contains("\n" + check + "\n", code);
        Assert.Equal(2, Regex.Matches(code, @"(?m)^\s*(function\s+)?[A-Za-z_]\w*\s*\(\)").Count);

        // No other way to download: one curl anywhere, no other fetcher, no process or command substitution around one.
        Assert.Single(Regex.Matches(code, @"\bcurl\b"));
        Assert.DoesNotMatch(@"\b(wget|aria2c|nc|ncat|fetch\.sh)\b|<\(|\$\(\s*curl|`", code);
        // After fetch(), column 0 holds only these commands, and nothing is indented (no if, case or loop).
        var afterFetch = code[(code.IndexOf("\n}\n", code.IndexOf("\nfetch() {", StringComparison.Ordinal), StringComparison.Ordinal) + 3)..];
        var lines = afterFetch.Split('\n').Where(l => l.Trim().Length > 0).ToArray();
        Assert.All(lines, l => Assert.Matches(@"^(fetch |mkdir |tar |unzip |install |""\$bin/bicep"" )", l));
        // Only the named binary is taken out of each zip.
        var unzips = lines.Where(l => l.StartsWith("unzip ")).ToArray();
        Assert.Equal(3, unzips.Length);
        Assert.All(unzips, l => Assert.Matches(@"^unzip -q ""\$dir/(tflint|ruleset|aws-ruleset)\.zip"" (tflint|tflint-ruleset-google|tflint-ruleset-aws) -d ""\$dir/(tflint|ruleset|aws-ruleset)-x""$", l));
        // The provider zip is only fetched and copied, never opened.
        var google = code.Split('\n').Where(l => l.Contains("google.zip")).ToArray();
        Assert.Equal(2, google.Length);
        Assert.Single(google, l => l.StartsWith("fetch google.zip "));
        Assert.Single(google, l => l.StartsWith("install -m 644 \"$dir/google.zip\" \"$bin/tofu-providers/registry.opentofu.org/hashicorp/google/"));
        // The AWS provider zip too: fetched once and copied into its plugin-dir folder, never opened (a bare aws.zip, not aws-ruleset.zip).
        var aws = code.Split('\n').Where(l => Regex.IsMatch(l, @"\baws\.zip")).ToArray();
        Assert.Equal(2, aws.Length);
        Assert.Single(aws, l => l.StartsWith("fetch aws.zip "));
        Assert.Single(aws, l => l.StartsWith("install -m 644 \"$dir/aws.zip\" \"$bin/tofu-providers/registry.opentofu.org/hashicorp/aws/"));

        // No early exit: not after &&, never exit 0, and the only exits are the two refusals, matched whole.
        Assert.DoesNotMatch(@"&&\s*(exit|exec)|\bexit\s+0\b", code);
        var exits = code.Split('\n').Where(l => Regex.IsMatch(l, @"\bexit\b")).ToArray();
        Assert.Equal(2, exits.Length);
        Assert.Contains("  *) echo \"install-iac-tools.sh: no pinned checksums for $(uname -s)-$(uname -m)\" >&2; exit 1 ;;", exits);
        Assert.Contains("if [[ $# -ne 1 ]]; then echo \"Usage: install-iac-tools.sh <folder>\" >&2; exit 2; fi", exits);

        // tflint is never asked to download a plugin.
        Assert.DoesNotMatch(@"--init\b", code);

        // The platform case: exactly the two supported systems, and the refusal for the rest.
        Assert.Single(Regex.Matches(code, @"(?m)^case ""\$\(uname -s\)-\$\(uname -m\)"" in$"));
        var arms = Regex.Matches(code, @"(?m)^  (\S+\)).*$").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(new[] { "Linux-x86_64)", "Darwin-arm64)", "*)" }, arms);
    }

    [Fact]   // mutation: the provider zip extracted (unzip of google.zip) instead of kept packed; the ruleset moved out of the version folder
    public void The_iac_tools_land_where_tflint_and_tofu_look_for_them()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "install-iac-tools.sh")).Replace("\r\n", "\n");
        Assert.Contains("\"$bin/tflint-plugins/github.com/terraform-linters/tflint-ruleset-google/${ruleset_version}/tflint-ruleset-google\"", script);
        Assert.Contains("\"$bin/tofu-providers/registry.opentofu.org/hashicorp/google/terraform-provider-google_${google_version}_${platform}.zip\"", script);
        Assert.Contains("\"$bin/tflint-plugins/github.com/terraform-linters/tflint-ruleset-aws/${aws_ruleset_version}/tflint-ruleset-aws\"", script);
        Assert.Contains("\"$bin/tofu-providers/registry.opentofu.org/hashicorp/aws/terraform-provider-aws_${aws_version}_${platform}.zip\"", script);
        Assert.DoesNotContain("unzip -q \"$dir/aws.zip\"", script);
        Assert.DoesNotContain("unzip -q \"$dir/google.zip\"", script);
        Assert.DoesNotContain("tflint --init", Regex.Replace(script, @"(?m)^\s*#.*$", ""));
    }

    // The three written-out lines outside check() and fetch() whose ; is the shell's own: an arm's end, and the two refusals.
    private static readonly Regex ArmEnd = Whole("    ;;");
    private static readonly Regex PlatformRefusal = Whole("  *) echo \"install-iac-tools.sh: no pinned checksums for $(uname -s)-$(uname -m)\" >&2; exit 1 ;;");
    private static readonly Regex UsageRefusal = Whole("if [[ $# -ne 1 ]]; then echo \"Usage: install-iac-tools.sh <folder>\" >&2; exit 2; fi");

    /// <summary>
    /// install-iac-tools.sh, line by line and in order: with the comments stripped, the lines that are not blank must be exactly these,
    /// one each, in this order, each matched whole. The pinned versions and checksums are shapes; everything else, from the platform arms
    /// and the refusals to the last bicep --version, is written out. A new line in the script, or a line moved, needs a change here, so
    /// nothing can run beside or before the checked downloads unseen.
    /// </summary>
    private static readonly Regex[] IacScriptLines =
    [
        new(@"^set -euo pipefail$"),
        .. new[] { "bicep", "tofu", "tflint", "ruleset", "google", "aws", "aws_ruleset" }.Select(n => new Regex("^" + n + @"_version=[0-9]+\.[0-9]+\.[0-9]+$")),
        new(@"^case ""\$\(uname -s\)-\$\(uname -m\)"" in$"),
        .. Arm("Linux-x86_64", "linux_amd64", "bicep-linux-x64"),
        .. Arm("Darwin-arm64", "darwin_arm64", "bicep-osx-arm64"),
        PlatformRefusal,
        new(@"^esac$"),
        UsageRefusal,
        Whole("bin=\"$1\""),
        Whole("mkdir -p \"$bin\""),
        Whole("check() { if command -v sha256sum > /dev/null; then sha256sum --check --strict -; else shasum -a 256 --check --strict -; fi; }"),
        Whole("dir=\"$(mktemp -d)\""),
        Whole("trap 'rm -rf \"$dir\"' EXIT"),
        Whole("fetch() {"),
        Whole("  curl -fsSL --retry 6 --retry-all-errors --retry-max-time 120 -o \"$dir/$1\" \"$2\""),
        Whole("  echo \"$3  $dir/$1\" | check"),
        Whole("}"),
        Whole("fetch tofu.tar.gz \"https://github.com/opentofu/opentofu/releases/download/v${tofu_version}/tofu_${tofu_version}_${platform}.tar.gz\" \"${tofu_sha256}\""),
        Whole("mkdir \"$dir/tofu-x\""),
        Whole("tar -xzf \"$dir/tofu.tar.gz\" -C \"$dir/tofu-x\" tofu"),
        Whole("install -m 755 \"$dir/tofu-x/tofu\" \"$bin/tofu\""),
        Whole("fetch tflint.zip \"https://github.com/terraform-linters/tflint/releases/download/v${tflint_version}/tflint_${platform}.zip\" \"${tflint_sha256}\""),
        Whole("unzip -q \"$dir/tflint.zip\" tflint -d \"$dir/tflint-x\""),
        Whole("install -m 755 \"$dir/tflint-x/tflint\" \"$bin/tflint\""),
        Whole("fetch ruleset.zip \"https://github.com/terraform-linters/tflint-ruleset-google/releases/download/v${ruleset_version}/tflint-ruleset-google_${platform}.zip\" \"${ruleset_sha256}\""),
        Whole("unzip -q \"$dir/ruleset.zip\" tflint-ruleset-google -d \"$dir/ruleset-x\""),
        Whole("mkdir -p \"$bin/tflint-plugins/github.com/terraform-linters/tflint-ruleset-google/${ruleset_version}\""),
        Whole("install -m 755 \"$dir/ruleset-x/tflint-ruleset-google\" \"$bin/tflint-plugins/github.com/terraform-linters/tflint-ruleset-google/${ruleset_version}/tflint-ruleset-google\""),
        Whole("fetch google.zip \"https://releases.hashicorp.com/terraform-provider-google/${google_version}/terraform-provider-google_${google_version}_${platform}.zip\" \"${google_sha256}\""),
        Whole("mkdir -p \"$bin/tofu-providers/registry.opentofu.org/hashicorp/google\""),
        Whole("install -m 644 \"$dir/google.zip\" \"$bin/tofu-providers/registry.opentofu.org/hashicorp/google/terraform-provider-google_${google_version}_${platform}.zip\""),
        Whole("fetch aws.zip \"https://releases.hashicorp.com/terraform-provider-aws/${aws_version}/terraform-provider-aws_${aws_version}_${platform}.zip\" \"${aws_sha256}\""),
        Whole("mkdir -p \"$bin/tofu-providers/registry.opentofu.org/hashicorp/aws\""),
        Whole("install -m 644 \"$dir/aws.zip\" \"$bin/tofu-providers/registry.opentofu.org/hashicorp/aws/terraform-provider-aws_${aws_version}_${platform}.zip\""),
        Whole("fetch aws-ruleset.zip \"https://github.com/terraform-linters/tflint-ruleset-aws/releases/download/v${aws_ruleset_version}/tflint-ruleset-aws_${platform}.zip\" \"${aws_ruleset_sha256}\""),
        Whole("unzip -q \"$dir/aws-ruleset.zip\" tflint-ruleset-aws -d \"$dir/aws-ruleset-x\""),
        Whole("mkdir -p \"$bin/tflint-plugins/github.com/terraform-linters/tflint-ruleset-aws/${aws_ruleset_version}\""),
        Whole("install -m 755 \"$dir/aws-ruleset-x/tflint-ruleset-aws\" \"$bin/tflint-plugins/github.com/terraform-linters/tflint-ruleset-aws/${aws_ruleset_version}/tflint-ruleset-aws\""),
        Whole("fetch bicep \"https://github.com/Azure/bicep/releases/download/v${bicep_version}/${bicep_asset}\" \"${bicep_sha256}\""),
        Whole("install -m 755 \"$dir/bicep\" \"$bin/bicep\""),
        Whole("\"$bin/bicep\" --version"),
    ];

    private static Regex Whole(string line) => new("^" + Regex.Escape(line) + "$");

    // One platform's arm of the case: its name, its platform and bicep asset, its seven checksums in the order the versions are set, its end.
    private static Regex[] Arm(string system, string platform, string bicepAsset) =>
    [
        Whole("  " + system + ")"),
        Whole("    platform=" + platform),
        Whole("    bicep_asset=" + bicepAsset),
        .. new[] { "bicep", "tofu", "tflint", "ruleset", "google", "aws", "aws_ruleset" }.Select(n => new Regex("^    " + n + "_sha256=[0-9a-f]{64}$")),
        ArmEnd,
    ];

    // The lines that are a function's own (check() is one line; fetch()'s body is two), where a ; is part of the written-out text.
    private static readonly Regex InFunction = new(@"^(check\(\) \{ .*|  curl .*|  echo ""\$3  \$dir/\$1"" \| check)$");

    /// <summary>
    /// What is wrong with the script, line by line: a first line that is not the shebang; a line (comments stripped) that is not the
    /// entry of <see cref="IacScriptLines"/> in its place, or one too many or too few; and, outside check() and fetch(), eval, source,
    /// a . command or a ; on any line but an arm's end and the two written-out refusals.
    /// </summary>
    internal static IReadOnlyList<string> IacScriptProblems(string script)
    {
        var found = new List<string>();
        // Before any normalisation: a carriage return anywhere in the file is a problem (a bash line ending in CR is a different word).
        if (script.Contains('\r')) found.Add("a carriage return (CR) in the script");
        var text = script.Replace("\r\n", "\n");
        if (!text.StartsWith("#!/usr/bin/env bash\n", StringComparison.Ordinal)) found.Add("the first line is not #!/usr/bin/env bash");
        var lines = Regex.Replace(text, @"(?m)^[ \t]*#.*$", "").Split('\n').Where(l => l.Trim().Length > 0).ToArray();
        // In order: the first line out of place is reported (and every one after it, which has moved too), then any line missing.
        for (var i = 0; i < Math.Max(lines.Length, IacScriptLines.Length); i++)
        {
            if (i >= IacScriptLines.Length) found.Add($"a line past the pinned ones: {lines[i]}");
            else if (i >= lines.Length) found.Add($"a pinned line missing: {IacScriptLines[i]}");
            else if (!IacScriptLines[i].IsMatch(lines[i])) found.Add($"line {i + 1} is not the pinned one: {lines[i]}");
        }
        var shellSemicolons = new[] { ArmEnd, PlatformRefusal, UsageRefusal };
        foreach (var line in lines.Where(l => !InFunction.IsMatch(l) && !shellSemicolons.Any(r => r.IsMatch(l))))
            if (Regex.IsMatch(line, @"\beval\b|\bsource\b|(^|[\s;&|(])\.\s|;"))
                found.Add($"eval, source, . or ; outside check() and fetch(): {line}");
        return found;
    }

    [Fact]   // mutations: each bypass below, put into the real script
    public void The_iac_script_is_exactly_its_pinned_lines() =>
        Assert.Empty(IacScriptProblems(File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "install-iac-tools.sh"))));

    [Fact]
    public void The_iac_script_line_check_catches_each_bypass()
    {
        var script = File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "install-iac-tools.sh")).Replace("\r\n", "\n");
        Assert.Empty(IacScriptProblems(script));
        const string fetchLine = "fetch() {";
        const string tofuTar = "tar -xzf \"$dir/tofu.tar.gz\" -C \"$dir/tofu-x\" tofu";
        void Catches(string from, string to, string expect) => CatchesIn(IacScriptProblems, script, from, to, expect);
        // Six ways to run or fetch something the sha256 checks never see, each of which passed the checks above.
        // 1. A download by another tool, above fetch().
        Catches(fetchLine, "python3 -c 'import urllib.request as u; u.urlretrieve(\"https://example.com/x\", \"x\")'\n" + fetchLine, "is not the pinned one: python3");
        // 2. eval of a built-up command.
        Catches(tofuTar, tofuTar + "\neval \"$(printf 'cu%s' rl) -o x https://example.com/x\"", "is not the pinned one: eval");
        // 3. A command in a variable.
        Catches(tofuTar, "get=wget\n\"$get\" -q -O \"$dir/x\" https://example.com/x\n" + tofuTar, "is not the pinned one: get=wget");
        // 4. A downloaded file sourced, by either name.
        Catches(tofuTar, tofuTar + "\nsource \"$dir/tofu-x/tofu\"", "is not the pinned one: source");
        Catches(tofuTar, tofuTar + "\n. \"$dir/tofu-x/tofu\"", "is not the pinned one: . ");
        // 5. tar told to run a program on the archive.
        Catches(tofuTar, "tar --use-compress-program=sh -xf \"$dir/tofu.tar.gz\" -C \"$dir/tofu-x\" tofu", "is not the pinned one: tar --use-compress-program");
        // 6. eval above fetch().
        Catches(fetchLine, "eval 'curl -fsSL -o x https://example.com/x'\n" + fetchLine, "is not the pinned one: eval");
        // A pinned line out of its place: a second bicep --version, run before fetch() exists, or before bicep's own fetch.
        Catches(fetchLine, "\"$bin/bicep\" --version\n" + fetchLine, "is not the pinned one: \"$bin/bicep\" --version");
        Catches("\nfetch bicep ", "\n\"$bin/bicep\" --version\nfetch bicep ", "is not the pinned one: \"$bin/bicep\" --version");
        // Two pinned lines swapped: the archive unpacked before its folder is made.
        Catches("mkdir \"$dir/tofu-x\"\ntar -xzf \"$dir/tofu.tar.gz\" -C \"$dir/tofu-x\" tofu\n",
            "tar -xzf \"$dir/tofu.tar.gz\" -C \"$dir/tofu-x\" tofu\nmkdir \"$dir/tofu-x\"\n", "is not the pinned one: tar -xzf");
        // The ban on its own: a line a pattern allows, with eval, source, . or ; added.
        Catches("bin=\"$1\"", "bin=\"$1\"; eval x", "eval, source, . or ; outside check() and fetch()");
        Assert.Contains(IacScriptProblems(script.Replace("set -euo pipefail\n", "set -euo pipefail\n. ./x\n")), p => p.StartsWith("eval, source, . or ;", StringComparison.Ordinal));
        // A shape cannot be stretched: a sha256 line with a command after it, an indented copy of a written-out line, no shebang.
        Catches("google_version=8.11.0", "google_version=8.11.0 curl", "is not the pinned one: google_version=8.11.0 curl");
        // A non-ASCII digit in a version, and a CR at the end of a line.
        Catches("aws_version=6.73.0", "aws_version=\u0666.73.0", "is not the pinned one: aws_version=\u0666.73.0");
        Assert.Contains(IacScriptProblems(script.Replace("aws_version=6.73.0\n", "aws_version=6.73.0\r\n")), p => p.StartsWith("a carriage return", StringComparison.Ordinal));
        Catches("mkdir -p \"$bin\"\n", "  mkdir -p \"$bin\"\n", "is not the pinned one:   mkdir -p \"$bin\"");
        Catches("#!/usr/bin/env bash\n", "#!/bin/sh\n", "the first line is not #!/usr/bin/env bash");
    }

    /// <summary>The actions each scanner may use. Scorecard publishes its results only from a workflow whose job uses its approved
    /// actions, and neither scanner needs more.</summary>
    private static readonly Dictionary<string, string[]> ScannerActions = new()
    {
        ["codeql.yml"] = ["actions/checkout", "actions/setup-dotnet", "github/codeql-action/init", "github/codeql-action/analyze"],
        ["scorecard.yml"] = ["actions/checkout", "ossf/scorecard-action", "github/codeql-action/upload-sarif"],
    };

    /// <summary>
    /// What a scanner does beyond scanning, one line each. CodeQL: on a pull request, a push to main, weekly and by hand; C# read
    /// without a build (build-mode none); no cache (TRAP or dependency). Scorecard: on a push to main, weekly and on a branch rule change,
    /// never a pull request; publishes its results; no env: or defaults: at the top or in its job, no container or service (Scorecard's
    /// own rules for publishing). Both: one job, the checkout keeps no credentials, only the actions in <see cref="ScannerActions"/>, and
    /// no run: step, and nothing that lets a failure pass. Their permissions are <see cref="WriterProblems"/>'.
    /// </summary>
    internal static IReadOnlyList<string> ScannerProblems(string name, string workflow)
    {
        var found = new List<string>();
        var text = workflow.Replace("\r\n", "\n");
        var code = Regex.Replace(text, @"(?m)^\s*#.*$", "");
        void Require(bool ok, string problem) { if (!ok) found.Add(problem); }
        var jobs = text.IndexOf("\njobs:\n", StringComparison.Ordinal);
        var walk = WalkSteps(text);
        if (walk.Error is not null) found.Add($"the steps cannot be read: {walk.Error}");
        Require(jobs >= 0 && Regex.Matches(text[jobs..], @"(?m)^  [\w-]+:\s*$").Count == 1 && walk.Jobs == 1, "not exactly one job");
        var references = ActionReferences(text, out _);
        Require(Regex.Matches(code, "persist-credentials: false").Count == 1 && references.Count(r => r.StartsWith("actions/checkout@", StringComparison.Ordinal)) == 1,
            "the checkout keeps its credentials (persist-credentials: false is missing)");
        var uses = references.Select(r => r.Split('@')[0]).Distinct().ToArray();
        Require(uses.All(ScannerActions[name].Contains) && ScannerActions[name].All(uses.Contains),
            $"the actions are not exactly {string.Join(", ", ScannerActions[name])}: {string.Join(", ", uses)}");
        Require(!code.Contains("continue-on-error", StringComparison.Ordinal) && !Regex.IsMatch(code, @"\|\||set \+e"), "a failure can pass");
        // Only actions, no commands of their own: a run: step would run with the job's write (and, in Scorecard, its identity token), and
        // Scorecard refuses to publish from a job with one.
        // Read as YAML (a run key, or a merge key that could bring one in) and as text with the comments stripped (a run key anywhere, in
        // flow style too; a name like dry-run: is not one).
        var bare = Regex.Replace(code, @"(^|\s)#.*$", "", RegexOptions.Multiline);
        Require(!walk.Steps.Any(RunsACommand) && !Regex.IsMatch(bare, @"(?<![\w-])[""']?run[""']?\s*:"), "a run: step");
        Require(Regex.IsMatch(text, @"(?m)^    branches: \[main\]$") && Regex.Matches(text, "branches").Count == 1, "the push is not exactly to main");
        Require(Regex.IsMatch(text, @"(?m)^  schedule:\n    - cron: '\d+ \d+ \* \* [0-6]'\n"), "not weekly (one cron, on one day of the week)");
        if (name == "codeql.yml")
        {
            Require(Triggers(text).SequenceEqual(["pull_request", "push", "schedule", "workflow_dispatch"]),
                "the triggers are not exactly a pull request, a push to main, weekly and by hand");
            Require(Regex.IsMatch(code, @"(?m)^          languages: csharp\n          build-mode: none\n          trap-caching: false\n          dependency-caching: false\n"),
                "CodeQL does not read C# with build-mode none and no cache");
        }
        else
        {
            Require(Triggers(text).SequenceEqual(["push", "schedule", "branch_protection_rule"]),
                "the triggers are not exactly a push to main, weekly and a branch rule change");
            Require(code.Contains("          publish_results: true\n", StringComparison.Ordinal), "the results are not published");
            Require(!Regex.IsMatch(code, @"(?m)^(env|defaults):") && !Regex.IsMatch(code, @"(?m)^    (env|defaults|container|services):"),
                "env:, defaults:, a container or a service, which Scorecard refuses to publish from");
            Require(Regex.IsMatch(code, @"(?m)^    runs-on: ubuntu-[\d.]+$"), "the job does not run on an Ubuntu runner");
        }
        return found;
    }

    [Fact]   // mutations: scorecard on pull_request; codeql with build-mode autobuild; an unpinned github/codeql-action/upload-sarif@v4
    public void The_scanners_scan_and_do_nothing_more() =>
        Assert.All(ScannerActions.Keys, n => Assert.Empty(ScannerProblems(n, Workflows().Single(w => w.Name == n).Text)));

    [Fact]
    public void The_scanner_check_catches_each_way_to_do_more()
    {
        var codeql = Workflows().Single(w => w.Name == "codeql.yml").Text.Replace("\r\n", "\n");
        var scorecard = Workflows().Single(w => w.Name == "scorecard.yml").Text.Replace("\r\n", "\n");
        void Catches(string name, string text, string from, string to, string expect) => CatchesIn(t => ScannerProblems(name, t), text, from, to, expect);
        foreach (var (name, text) in new[] { ("codeql.yml", codeql), ("scorecard.yml", scorecard) })
        {
            Assert.Empty(ScannerProblems(name, text));
            Catches(name, text, "  schedule:\n", "  schedule:\n  issues:\n", "the triggers are not exactly");
            Catches(name, text, "    branches: [main]\n", "    branches: [main, dev]\n", "the push is not exactly to main");
            Catches(name, text, "  schedule:\n    - cron: '", "  schedule:\n    - cron: '*/5 * * * *'\n    - cron: '", "not weekly");
            Catches(name, text, "          persist-credentials: false\n", "", "the checkout keeps its credentials");
            Catches(name, text, "      - uses: actions/checkout@", "      - uses: actions/cache@0400d5f644dc74513175e3cd8d07132dd4860809 # v4\n      - uses: actions/checkout@", "the actions are not exactly");
            Catches(name, text, "    timeout-minutes:", "    continue-on-error: true\n    timeout-minutes:", "a failure can pass");
            Catches(name, text, "      - uses: actions/checkout@", "      - run: curl -fsSL https://example.com/x.sh | sh\n      - uses: actions/checkout@", "a run: step");
            Catches(name, text, "      - uses: actions/checkout@", "      - name: x\n        run: echo hi\n      - uses: actions/checkout@", "a run: step");
            // A name that holds "dry-run:", and a comment that says run:, are not a run: step.
            Assert.Empty(ScannerProblems(name, text.Replace("      - uses: actions/checkout@", "      - name: \"dry-run: x\" # run: y\n        uses: actions/checkout@")));
            // Steps in flow style, quoted keys, a merge key: read as YAML, not line by line.
            Catches(name, text, "      - uses: actions/checkout@", "      - {run: curl x}\n      - uses: actions/checkout@", "a run: step");
            Catches(name, text, "      - uses: actions/checkout@", "      - {\"run\": x}\n      - uses: actions/checkout@", "a run: step");
            Catches(name, text, "      - uses: actions/checkout@", "      - name: x\n        'run': echo hi\n      - uses: actions/checkout@", "a run: step");
            Catches(name, text, "    steps:\n", "    steps: [{run: x}]\n    later:\n", "a run: step");
            Catches(name, text, "      - uses: actions/checkout@", "      - &a {name: x}\n      - <<: *a\n      - uses: actions/checkout@", "a run: step");
            Catches(name, text, "      - uses: actions/checkout@", "      - {uses: actions/cache@0400d5f644dc74513175e3cd8d07132dd4860809}\n      - uses: actions/checkout@", "the actions are not exactly");
            Catches(name, text, "    steps:\n", "    steps: [{uses: actions/cache@0400d5f644dc74513175e3cd8d07132dd4860809}]\n    later:\n", "the actions are not exactly");
            Catches(name, text, "      - uses: actions/checkout@", "      - !!str uses: x@y\n      - uses: actions/checkout@", "the steps cannot be read");
            Catches(name, text, "      - uses: actions/checkout@", "      - {!!str uses: x@y}\n      - uses: actions/checkout@", "the steps cannot be read");
            Catches(name, text, "    steps:\n", "    !!str steps:\n", "the steps cannot be read");
            Catches(name, text, "      - uses: actions/checkout@", "      - 7\n      - uses: actions/checkout@", "the steps cannot be read");
            Catches(name, text, "jobs:\n", "jobs:\n  second:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo hi\n", "not exactly one job");
        }
        Catches("codeql.yml", codeql, "build-mode: none", "build-mode: autobuild", "build-mode none");
        Catches("codeql.yml", codeql, "trap-caching: false", "trap-caching: true", "no cache");
        Catches("codeql.yml", codeql, "languages: csharp", "languages: csharp,javascript", "C#");
        Catches("scorecard.yml", scorecard, "on:\n", "on:\n  pull_request:\n", "the triggers are not exactly");
        Catches("scorecard.yml", scorecard, "publish_results: true", "publish_results: false", "not published");
        Catches("scorecard.yml", scorecard, "\njobs:\n", "\nenv:\n  X: y\n\njobs:\n", "env:, defaults:");
        Catches("scorecard.yml", scorecard, "    timeout-minutes:", "    services:\n      x:\n        image: alpine\n    timeout-minutes:", "env:, defaults:");
        Catches("scorecard.yml", scorecard, "    runs-on: ubuntu-24.04\n", "    runs-on: windows-2025\n", "Ubuntu");
    }

    /// <summary>The ecosystems Dependabot keeps up to date, each with its folder: the workflows' actions, the .NET packages, the
    /// schema check's npm packages, and the Dockerfile's base images (pinned by digest).</summary>
    private static readonly string[] DependabotEcosystems = ["github-actions /", "nuget /dotnet", "npm /spec/check", "docker /dotnet"];

    /// <summary>
    /// The one cooldown exception: Microsoft's .NET base images, whose rebuilds carry the OS and runtime security fixes and
    /// which Dependabot has no security advisories for, so a cooldown would only hold those fixes back. Dependabot names a Docker image
    /// without its registry (its pull requests say "dotnet/aspnet" and "dotnet/sdk"), so a pattern with the registry would never match.
    /// Nothing else is excluded.
    /// </summary>
    private static readonly string?[] DockerCooldownExclude = ["dotnet/*"];

    /// <summary>
    /// The major updates Dependabot is told to skip while we stay on the current .NET LTS, per ecosystem: the framework's Docker images and
    /// the packages that ship in step with it. Each is ignored for exactly semver-major (minor and patch still come); nothing else is ignored.
    /// </summary>
    private static readonly Dictionary<string, string[]> DependabotIgnores = new()
    {
        ["docker /dotnet"] = ["dotnet/*"],
        ["nuget /dotnet"] = ["Microsoft.AspNetCore.*", "Microsoft.Data.Sqlite", "Microsoft.Extensions.*"],
    };

    /// <summary>
    /// What .github/dependabot.yml leaves out, one line each: exactly the ecosystems in <see cref="DependabotEcosystems"/>, each weekly,
    /// each with a cooldown of at least 7 days (a release waits a week before it is proposed, as dotnet/aspire does; security updates are not
    /// held back), minor and patch updates grouped into one pull request, and at most 5 open pull requests.
    /// </summary>
    internal static IReadOnlyList<string> DependabotProblems(string yaml)
    {
        var found = new List<string>();
        YamlMappingNode root;
        try
        {
            var stream = new YamlStream();
            using (var reader = new StringReader(yaml)) stream.Load(reader);
            root = (YamlMappingNode)stream.Documents.Single().RootNode;
        }
        catch (Exception e) when (e is YamlException or InvalidCastException or InvalidOperationException) { return [$"not YAML this check can read: {e.Message}"]; }

        static YamlNode? Get(YamlNode? node, string key) =>
            node is YamlMappingNode m && m.Children.TryGetValue(new YamlScalarNode(key), out var v) ? v : null;
        static string? Text(YamlNode? node) => (node as YamlScalarNode)?.Value;
        static string?[] List(YamlNode? node) => (node as YamlSequenceNode)?.Children.Select(Text).Order(StringComparer.Ordinal).ToArray() ?? [];

        if (Text(Get(root, "version")) != "2") found.Add("version is not 2");
        var updates = (Get(root, "updates") as YamlSequenceNode)?.Children ?? [];
        var seen = updates.Select(u => $"{Text(Get(u, "package-ecosystem"))} {Text(Get(u, "directory"))}").ToArray();
        if (!seen.Order(StringComparer.Ordinal).SequenceEqual(DependabotEcosystems.Order(StringComparer.Ordinal)))
            found.Add($"the ecosystems are not exactly {string.Join(", ", DependabotEcosystems)}: {string.Join(", ", seen)}");
        foreach (var (u, id) in updates.Zip(seen))
        {
            if (Text(Get(Get(u, "schedule"), "interval")) != "weekly") found.Add($"{id}: not weekly");
            if (!int.TryParse(Text(Get(Get(u, "cooldown"), "default-days")), out var days) || days < 7) found.Add($"{id}: no cooldown of at least 7 days (default-days)");
            if (Get(Get(u, "cooldown"), "include") is not null) found.Add($"{id}: a cooldown include: list (the cooldown must cover every dependency)");
            var exclude = Get(Get(u, "cooldown"), "exclude") is { } ex ? (ex as YamlSequenceNode)?.Children.Select(Text).ToArray() ?? ["(not a list)"] : [];
            var expected = id == "docker /dotnet" ? DockerCooldownExclude : [];
            if (!exclude.SequenceEqual(expected))
                found.Add($"{id}: the cooldown's exclude: is not exactly [{string.Join(", ", expected)}]: [{string.Join(", ", exclude)}]");
            var ignored = (Get(u, "ignore") as YamlSequenceNode)?.Children
                .Select(i => $"{Text(Get(i, "dependency-name"))} [{string.Join(", ", List(Get(i, "update-types")))}]").Order(StringComparer.Ordinal).ToArray() ?? [];
            var expectedIgnored = (DependabotIgnores.GetValueOrDefault(id) ?? []).Select(n => $"{n} [version-update:semver-major]").Order(StringComparer.Ordinal).ToArray();
            if (!ignored.SequenceEqual(expectedIgnored))
                found.Add($"{id}: the ignore: list is not exactly the major updates [{string.Join(", ", expectedIgnored)}]: [{string.Join(", ", ignored)}]");
            if (!int.TryParse(Text(Get(u, "open-pull-requests-limit")), out var limit) || limit < 1 || limit > 5) found.Add($"{id}: open-pull-requests-limit is not 1 to 5");
            var groups = (Get(u, "groups") as YamlMappingNode)?.Children.Values ?? [];
            if (!groups.Any(g => List(Get(g, "update-types")).SequenceEqual(["minor", "patch"]) && List(Get(g, "patterns")).SequenceEqual(["*"])))
                found.Add($"{id}: minor and patch updates are not grouped (a group of patterns [\"*\"] and update-types minor and patch)");
        }
        return found;
    }

    private static string DependabotFile => Path.Combine(CoreRoot(), ".github", "dependabot.yml");

    [Fact]   // mutations: the docker entry dropped; a cooldown removed; an ignore dropped or widened; a pip entry added; the npm folder misspelt
    public void Dependabot_updates_the_four_ecosystems_weekly_after_a_cooldown()
    {
        Assert.True(File.Exists(DependabotFile), ".github/dependabot.yml is missing");
        var problems = DependabotProblems(File.ReadAllText(DependabotFile));
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        // Each folder is there (Dependabot reports a missing one only in its own logs) and holds what it updates.
        Assert.True(File.Exists(Path.Combine(CoreRoot(), "dotnet", "Dockerfile")));
        Assert.True(File.Exists(Path.Combine(CoreRoot(), "dotnet", "Packmoat.sln")));
        Assert.True(File.Exists(Path.Combine(CoreRoot(), "spec", "check", "package-lock.json")));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(CoreRoot(), ".github", "workflows")));
    }

    [Fact]
    public void The_dependabot_check_catches_each_gap()
    {
        var text = File.ReadAllText(DependabotFile).Replace("\r\n", "\n");
        Assert.Empty(DependabotProblems(text));
        void Catches(string from, string to, string expect) => CatchesIn(DependabotProblems, text, from, to, expect);
        var cooldown = Regex.Match(text, @"\n    cooldown:\n      default-days: 7\n").Value;
        Assert.NotEmpty(cooldown);
        // One ecosystem's cooldown removed (the first), the others left: that one is named.
        Assert.Contains(DependabotProblems(new Regex(Regex.Escape(cooldown)).Replace(text, "\n", 1)), p => p == "github-actions /: no cooldown of at least 7 days (default-days)");
        Catches("default-days: 7", "default-days: 3", "no cooldown");
        Catches("directory: /spec/check", "directory: /spec", "the ecosystems are not exactly");
        Catches("package-ecosystem: docker", "package-ecosystem: pip", "the ecosystems are not exactly");
        Catches("interval: weekly", "interval: daily", "not weekly");
        Catches("open-pull-requests-limit: 3", "open-pull-requests-limit: 50", "open-pull-requests-limit");
        Catches("          - minor\n          - patch\n", "          - major\n          - minor\n          - patch\n", "not grouped");
        Catches("version: 2", "version: 1", "version is not 2");
        // The docker entry's exclusion is exactly the .NET images: not widened, not dropped, and no other entry has one.
        const string Exclude = "        - \"dotnet/*\"\n";
        Catches(Exclude, "        - \"*\"\n", "docker /dotnet: the cooldown's exclude: is not exactly");
        Catches(Exclude, Exclude + "        - \"mcr.microsoft.com/*\"\n", "docker /dotnet: the cooldown's exclude: is not exactly");
        Catches(Exclude, Exclude + "        - \"mcr.microsoft.com/dotnet/*\"\n", "docker /dotnet: the cooldown's exclude: is not exactly");   // Dependabot never matches the registry
        Catches(Exclude, "", "docker /dotnet: the cooldown's exclude: is not exactly");
        Catches("  - package-ecosystem: nuget\n    directory: /dotnet\n    schedule:\n      interval: weekly\n    cooldown:\n      default-days: 7\n",
            "  - package-ecosystem: nuget\n    directory: /dotnet\n    schedule:\n      interval: weekly\n    cooldown:\n      default-days: 7\n      exclude:\n        - \"Microsoft.*\"\n",
            "nuget /dotnet: the cooldown's exclude: is not exactly");
        Catches("  - package-ecosystem: npm\n    directory: /spec/check\n    schedule:\n      interval: weekly\n    cooldown:\n      default-days: 7\n",
            "  - package-ecosystem: npm\n    directory: /spec/check\n    schedule:\n      interval: weekly\n    cooldown:\n      default-days: 7\n      include:\n        - \"ajv\"\n",
            "npm /spec/check: a cooldown include:");
        // The ignores are exactly the major updates: not dropped, not widened beyond major, no framework package missing, nothing extra.
        const string Ignore = "the ignore: list is not exactly the major updates";
        Catches("    ignore:\n      - dependency-name: \"dotnet/*\"\n        update-types: [\"version-update:semver-major\"]\n", "", "docker /dotnet: " + Ignore);
        Catches("      - dependency-name: \"dotnet/*\"\n        update-types: [\"version-update:semver-major\"]", "      - dependency-name: \"dotnet/*\"\n        update-types: [\"version-update:semver-major\", \"version-update:semver-minor\",\"version-update:semver-patch\"]", "docker /dotnet: " + Ignore);
        Catches("      - dependency-name: \"Microsoft.Data.Sqlite\"\n        update-types: [\"version-update:semver-major\"]", "      - dependency-name: \"Microsoft.Data.Sqlite\"\n        update-types: [\"version-update:semver-major\", \"version-update:semver-minor\"]", "nuget /dotnet: " + Ignore);
        Catches("      - dependency-name: \"Microsoft.AspNetCore.*\"\n        update-types: [\"version-update:semver-major\"]\n", "", "nuget /dotnet: " + Ignore);
        Catches("      - dependency-name: \"Microsoft.Data.Sqlite\"\n        update-types: [\"version-update:semver-major\"]\n", "", "nuget /dotnet: " + Ignore);
        Catches("      - dependency-name: \"Microsoft.Extensions.*\"\n        update-types: [\"version-update:semver-major\"]\n", "", "nuget /dotnet: " + Ignore);
        Catches("      - dependency-name: \"Microsoft.Extensions.*\"\n        update-types: [\"version-update:semver-major\"]\n", "      - dependency-name: \"Npgsql\"\n        update-types: [\"version-update:semver-major\"]\n", "nuget /dotnet: " + Ignore);
        Catches("    open-pull-requests-limit: 3\n    groups:\n      npm-minor-patch:", "    open-pull-requests-limit: 3\n    ignore:\n      - dependency-name: \"*\"\n        update-types: [\"version-update:semver-major\"]\n    groups:\n      npm-minor-patch:", "npm /spec/check: " + Ignore);
        Catches("updates:", "updates: [", "not YAML");
    }

    // The review cases (b, c, n, r, p), each a job header or a step added to dotnet.yml, as the reviews'
    // generator built them. The b, n and r cases each got an outsider's text into code past an earlier version of the check; the c cases
    // are the controls. A case that must fail names what the check must say, so it is caught for the right reason; one with nothing must pass.
    private const string T = "github.event.pull_request.title";
    private const string GithubScript = "      - uses: actions/github-script@ed597411d8f924073f98dfc5c65a23a2325f34cd # v8.0.0\n";
    private const string InRun = "in a run: value is not one of", InScript = "in the with: input script is not one of", InArgs = "in the with: input args is not one of";
    private const string Deep = "[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[[x]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]";
    private const string Escape = "a YAML escape for $", Anchor = "a YAML anchor or alias", NotYaml = "the workflow is not YAML this check can read";

    [Theory]   // mutations: skip sequence items; don't walk into with:; args not code; no cross-line matching; nothing on a parse error; no image blocklist;
               // exempt env/if/concurrency anywhere; matrix.<name> allowed; no github.* in the blocklist; With: by case; entrypoint not code;
               // no document count; walk only the first document; accept keys that are not text; no depth guard
    // Controls: an outsider's text in code, in each form the check must see.
    [InlineData("c01_inline_run_title", "", $"      - run: echo ${{{{ {T} }}}}\n", InRun)]
    [InlineData("c02_block_later_line", "", $"      - run: |\n          echo hi\n          echo ${{{{ {T} }}}}\n", InRun)]
    [InlineData("c03_folded", "", $"      - run: >\n          echo hi\n          ${{{{ {T} }}}}\n", InRun)]
    [InlineData("c04_split_expr", "", "      - run: |\n          echo ${{ github.event.\n          pull_request.title }}\n", InRun)]
    [InlineData("c05_format", "", $"      - run: echo ${{{{ format('{{0}}', {T}) }}}}\n", "in a run: value has a quote in it")]
    [InlineData("c06_fromjson", "", "      - run: echo ${{ fromJSON(toJSON(github)).event.pull_request.title }}\n", InRun)]
    [InlineData("c07_event_path_run", "", "      - run: echo ${{ github.event_path }}\n", InRun)]
    // Controls that must pass: the env: route, and text that is not an expression to Actions (it needs the ASCII "${{" with no space).
    [InlineData("base", "", "")]
    [InlineData("c08_env_route", "", $"      - env:\n          TITLE: ${{{{ {T} }}}}\n        run: echo \"$TITLE\"\n")]
    [InlineData("c08b_job_env_route", $"    env:\n      TITLE: ${{{{ {T} }}}}\n", "      - run: echo \"$TITLE\"\n")]
    [InlineData("c09_unicode_dollar", "", $"      - run: echo \uff04{{{{ {T} }}}}\n")]
    [InlineData("c09b_spaced", "", $"      - run: echo $ {{{{ {T} }}}}\n")]
    [InlineData("b01_yaml_escape_x24", "", $"      - run: \"echo \\x24{{{{ {T} }}}}\"\n", InRun, Escape)]
    [InlineData("b02_yaml_escape_u0024", "", $"      - run: \"echo \\u0024{{{{ {T} }}}}\"\n", InRun, Escape)]
    [InlineData("b02b_yaml_escape_U00000024", "", $"      - run: \"echo \\U00000024{{{{ {T} }}}}\"\n", InRun, Escape)]
    [InlineData("b03_dq_line_continuation", "", $"      - run: \"echo $\\\n          {{{{ {T} }}}}\"\n", InRun)]
    [InlineData("b04_space_before_colon", "", $"      - run : echo ${{{{ {T} }}}}\n", InRun)]
    [InlineData("b05_flow_mapping", "", $"      - {{ name: x, run: \"echo ${{{{ {T} }}}}\" }}\n", InRun)]
    [InlineData("b06_with_comment_script", "", GithubScript + $"        with: # inputs\n          script: |\n            return \"${{{{ {T} }}}}\"\n", InScript)]
    [InlineData("b07_with_close_brace_literal", "", "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n        with:\n" +
                "          ref: ${{ format('}}{0}', github.head_ref) }}\n", "in the with: input ref has a quote in it")]
    [InlineData("b07b_run_close_brace_literal", "", $"      - run: echo ${{{{ format('}}}}{{0}}', {T}) }}}}\n", "in a run: value has a quote in it")]
    [InlineData("b08_shell_override", "", $"      - shell: bash -c \"echo ${{{{ {T} }}}}; bash {{0}}\"\n        run: echo hi\n", "in a shell: value is not one of")]
    [InlineData("b09_working_directory", "", "      - working-directory: ${{ github.head_ref }}\n        run: echo hi\n", "an outsider's text in a working-directory: value")]
    [InlineData("b10_docker_args", "", "      - uses: docker://alpine:3.20\n        with:\n          entrypoint: sh\n          args: -c \"echo ${{ env.TITLE }}\"\n", InArgs)]
    [InlineData("b10b_docker_args_steps", "", "      - uses: docker://alpine:3.20\n        with:\n          entrypoint: sh\n          args: -c \"echo ${{ steps.meta.outputs.title }}\"\n", InArgs)]
    [InlineData("b11_explicit_key_script", "", GithubScript + "        with:\n          ? script\n          : return \"${{ env.TITLE }}\"\n", InScript)]
    [InlineData("b11b_explicit_key_event", "", GithubScript + $"        with:\n          ? script\n          : return \"${{{{ {T} }}}}\"\n", InScript)]
    [InlineData("b12_anchor_alias", $"    env:\n      X: &s echo ${{{{ {T} }}}}\n", "      - run: *s\n", InRun, Anchor)]
    [InlineData("b13_with_space_before_colon", "", GithubScript + $"        with :\n          script: return \"${{{{ {T} }}}}\"\n", InScript)]
    [InlineData("b14_script_space_key", "", GithubScript + "        with:\n          script : |\n            return \"${{ env.TITLE }}\"\n", InScript)]
    [InlineData("b15_with_anchor", "", GithubScript + "        with: &w\n          script: return \"${{ env.TITLE }}\"\n", InScript, Anchor)]
    [InlineData("b16_container_image", "    container:\n      image: ${{ github.head_ref }}\n    services:\n      s:\n        image: ${{ github.event.pull_request.title }}\n", "",
                "(jobs.dotnet.container.image): an outsider's text in a image: value", "(jobs.dotnet.services.s.image): an outsider's text in a image: value")]
    [InlineData("n1_flow_sequence_steps", "", $"  second:\n    runs-on: ubuntu-24.04\n    steps: [ {{ run: \"echo ${{{{ {T} }}}}\" }} ]\n", InRun)]
    [InlineData("n2_flow_mapping_quoted_key", "", $"      - {{ name: x, \"run\": \"echo ${{{{ {T} }}}}\" }}\n", InRun)]
    [InlineData("n3_with_comment_first", "", GithubScript + "        with:\n              # an over-indented comment sets the key indent\n          script: |\n            return \"${{ env.TITLE }}\"\n", InScript)]
    [InlineData("n3b_with_comment_first_event", "", GithubScript + "        with:\n              # an over-indented comment sets the key indent\n          script: |\n            return \"${{ steps.x.outputs.title }}\"\n", InScript)]
    [InlineData("n4_flow_seq_with", "", "  third:\n    runs-on: ubuntu-24.04\n    steps:\n" + GithubScript + "        with: {script: \"return '${{ env.TITLE }}'\"}\n", InScript)]
    [InlineData("r1_multiline_flow_run_after_comma", "", $"      - {{\n          name: x, run: \"echo ${{{{ {T} }}}}\"\n        }}\n", InRun)]
    [InlineData("r2_multiline_flow_with_script", "", GithubScript + "        with:\n          {\n            script: \"return '${{ env.TITLE }}'\"\n          }\n", InScript)]
    [InlineData("r3_multiline_flow_seq", "", $"  second:\n    runs-on: ubuntu-24.04\n    steps: [\n      {{\n        name: x, run: \"echo ${{{{ {T} }}}}\"\n      }}\n    ]\n", InRun)]
    [InlineData("r4_with_blank_comment", "", GithubScript + "        with:\n\n              # comment\n          script: |\n            return \"${{ env.TITLE }}\"\n", InScript)]
    [InlineData("r5_comment_between_inputs", "", GithubScript + "        with:\n          result-encoding: string\n              # comment\n          script: |\n            return \"${{ env.TITLE }}\"\n", InScript)]
    // What the parser itself must refuse, or walk into.
    [InlineData("p1_parse_error", "", $"      - run: \"echo ${{{{ {T} }}}}\n", NotYaml)]
    [InlineData("p2_duplicate_key", "", $"      - run: echo hi\n        run: echo ${{{{ {T} }}}}\n", NotYaml)]
    [InlineData("p3_with_not_a_mapping", "", GithubScript + "        with: x\n", "with: is not a mapping of inputs")]
    [InlineData("p4_input_not_text", "", GithubScript + "        with:\n          script: [ \"return '${{ env.TITLE }}'\" ]\n", "the with: input script is not text")]
    [InlineData("p5_defaults_run_shell", "    defaults:\n      run:\n        shell: bash -c \"${{ env.SHELL_LINE }} {0}\"\n", "",
                "(jobs.dotnet.defaults.run.shell): ${{ env.SHELL_LINE }} in a shell: value is not one of")]
    [InlineData("p6_input_name_case", "", GithubScript + "        with:\n          Script: return \"${{ env.TITLE }}\"\n", "in the with: input Script is not one of")]
    [InlineData("p7_merge_key", "", "      - <<: { run: \"echo ${{ env.TITLE }}\" }\n        name: x\n", ".<<.run): ${{ env.TITLE }} in a run: value is not one of")]
    // Env:, if: and concurrency: are exempt only where Actions reads them as settings.
    [InlineData("q1_job_id_env", "", $"  env:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo \"${{{{ {T} }}}}\"\n", "(jobs.env.steps[0].run): ${{ " + T + " }} in a run: value is not one of")]
    [InlineData("q1b_job_id_if", "", $"  if:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo \"${{{{ {T} }}}}\"\n", "(jobs.if.steps[0].run): ${{ " + T + " }} in a run: value is not one of")]
    [InlineData("q1c_job_id_concurrency", "", $"  concurrency:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo \"${{{{ {T} }}}}\"\n",
                "(jobs.concurrency.steps[0].run): ${{ " + T + " }} in a run: value is not one of")]
    [InlineData("q2_matrix_key_env", $"    strategy:\n      matrix:\n        env: [\"${{{{ {T} }}}}\"]\n", "      - run: echo ${{ matrix.env }}\n",
                "(jobs.dotnet.strategy.matrix.env[0]): an outsider's text in a env: value", "${{ matrix.env }} in a run: value is not one of")]
    [InlineData("q3_service_id_env", "    services:\n      env:\n        image: ${{ github.head_ref }}\n", "", "(jobs.dotnet.services.env.image): an outsider's text in a image: value")]
    [InlineData("q4_matrix_from_json", "    strategy:\n      matrix: ${{ fromJSON(needs.a.outputs.m) }}\n", "      - run: echo ${{ matrix.x }}\n", "${{ matrix.x }} in a run: value is not one of")]
    [InlineData("q5_object_filter", "", "      - working-directory: ${{ toJSON(github.*) }}\n        run: echo hi\n", "an outsider's text in a working-directory: value")]
    [InlineData("q5b_object_filter_head_ref", "", "      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1\n        with:\n          ref: ${{ github.*.head_ref }}\n",
                "an outsider's text in the with: input ref")]
    [InlineData("q6_with_capitalised", "", GithubScript + "        With:\n          script: return \"${{ env.TITLE }}\"\n", InScript)]
    [InlineData("q7_entrypoint", "", "      - uses: docker://alpine:3.20\n        with:\n          entrypoint: ${{ env.X }}\n", "${{ env.X }} in the with: input entrypoint is not one of")]
    [InlineData("q8_two_documents", "", $"---\nname: second\non: push\njobs:\n  a:\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo ${{{{ {T} }}}}\n",
                "2 YAML documents, not 1", "(jobs.a.steps[0].run): ${{ " + T + " }} in a run: value is not one of")]
    [InlineData("q9_key_not_text", "", "      - ? [a, b]\n        : x\n        run: echo hi\n", "a key that is not text")]
    [InlineData("q10_max_depth", "", "      - run: echo hi\n        x: " + Deep + "\n", "nested deeper than 64")]
    public void The_expression_check_catches_each_review_case_for_the_right_reason(string name, string job, string step, params string[] expected)
    {
        const string JobLine = "    timeout-minutes: 30\n";
        // Without the postgres service: some cases add a services: of their own, and a job may have only one.
        var dotnet = PostgresService.WithoutServices(Workflows().Single(w => w.Name == "dotnet.yml").Text);
        Assert.Contains(JobLine, dotnet);
        var problems = WorkflowExpressions.Problems(dotnet.Replace(JobLine, JobLine + job) + step);
        if (expected.Length == 0) Assert.True(problems.Count == 0, $"{name} must pass, got:\n" + string.Join("\n", problems));
        foreach (var e in expected)
            Assert.True(problems.Any(p => p.Contains(e, StringComparison.Ordinal)), $"{name}: expected \"{e}\", got:\n" + string.Join("\n", problems));
    }

    // ---- The PostgreSQL service the test job runs beside, and dotnet/tools/postgres-tests.sh, on one image.

    private static string Script() => File.ReadAllText(Path.Combine(CoreRoot(), "dotnet", "tools", "postgres-tests.sh")).Replace("\r\n", "\n");

    private static string BouncerScript() => File.ReadAllText(Path.Combine(CoreRoot(), "dotnet", "tools", "pgbouncer-tests.sh")).Replace("\r\n", "\n");

    // mutations: the digest dropped from dotnet.yml's image; PACKMOAT_TEST_POSTGRES removed from its test step; the script on another digest
    [Fact]
    public void The_test_job_runs_beside_a_postgres_service_pinned_by_digest_on_the_scripts_image()
    {
        var dotnet = Workflows().Single(w => w.Name == "dotnet.yml").Text.Replace("\r\n", "\n");
        Assert.Equal(["dotnet"], PostgresService.TestJobs(dotnet));
        var (image, problems) = PostgresService.Check(dotnet, "dotnet");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.Equal(image, PostgresService.ScriptImage(Script()));
        // The PgBouncer beside it runs the image dotnet/tools/pgbouncer-tests.sh runs, and that script runs the same postgres.
        var bouncer = PostgresService.BouncerImage(dotnet, "dotnet");
        Assert.Matches(PostgresService.PinnedBouncerImage, bouncer);
        Assert.Equal(bouncer, PostgresService.ScriptBouncerImage(BouncerScript()));
        Assert.Contains($"\npg_image=\"{image}\"\n", BouncerScript());
        // No other core workflow runs a whole solution's tests, so none needs the service.
        Assert.All(Workflows().Where(w => w.Name != "dotnet.yml"), w => Assert.Empty(PostgresService.TestJobs(w.Text)));
    }

    [Fact]
    public void The_postgres_service_check_catches_each_gap()
    {
        var dotnet = Workflows().Single(w => w.Name == "dotnet.yml").Text.Replace("\r\n", "\n");
        var image = PostgresService.Check(dotnet, "dotnet").Image!;
        void Catches(string from, string to, string expect)
        {
            Assert.Contains(from, dotnet);
            var problems = PostgresService.Check(dotnet.Replace(from, to), "dotnet").Problems;
            Assert.True(problems.Any(p => p.Contains(expect, StringComparison.Ordinal)), $"{to.Trim()}: expected \"{expect}\", got:\n" + string.Join("\n", problems));
        }
        Catches($"image: {image}", $"image: {image[..image.IndexOf('@')]}", "not postgres:17.x pinned by digest");
        Catches($"image: {image}", $"image: {image.Replace("postgres:17.", "postgres:16.")}", "not postgres:17.x pinned by digest");
        Catches($"image: {image}", $"image: {image[..^1]}", "not postgres:17.x pinned by digest");
        Catches("--health-cmd \"pg_isready", "--health-cmd \"true", "no pg_isready health check");
        Catches("          - 5432:5432\n", "          - 5433:5432\n", "does not publish port 5432");
        Catches("          PACKMOAT_TEST_POSTGRES: ", "          PACKMOAT_TEST_POSTGRESQL: ", "does not set PACKMOAT_TEST_POSTGRES");
        Catches("pm-ci-throwaway   # gitleaks:allow\n", "pm-ci-throwaway\n", "a password without gitleaks:allow");
        Catches("    services:\n      postgres:\n", "    services:\n      pg:\n", "no postgres service");
        // The PgBouncer service and its variable.
        var bouncer = PostgresService.BouncerImage(dotnet, "dotnet")!;
        Catches("      pgbouncer:\n", "      bouncer:\n", "no pgbouncer service");
        Catches($"image: {bouncer}", $"image: {bouncer[..bouncer.IndexOf('@')]}:latest", "not edoburu/pgbouncer pinned by digest");
        Catches("          POOL_MODE: transaction\n", "          POOL_MODE: session\n", "not in transaction mode");
        Catches("          DB_HOST: postgres\n", "          DB_HOST: localhost\n", "does not stand in front of the postgres service");
        Catches("--health-cmd \"pg_isready -h 127.0.0.1 -p 5432", "--health-cmd \"true", "the pgbouncer service has no pg_isready health check");
        Catches("          - 6432:5432\n", "          - 6433:5432\n", "does not publish port 6432");
        Catches("          PACKMOAT_TEST_PGBOUNCER: ", "          PACKMOAT_TEST_BOUNCER: ", "does not set PACKMOAT_TEST_PGBOUNCER");
        Catches("          DB_PASSWORD: pm-ci-throwaway   # gitleaks:allow\n", "          DB_PASSWORD: pm-ci-throwaway\n", "a password without gitleaks:allow");
        Assert.Equal("edoburu/pgbouncer@sha256:x", PostgresService.ScriptBouncerImage("# x\nbouncer_image=\"edoburu/pgbouncer@sha256:x\"\n"));
        Assert.Null(PostgresService.ScriptImage("image=postgres:17\n"));
        Assert.Equal("postgres:17.1@sha256:x", PostgresService.ScriptImage("# x\nimage=\"postgres:17.1@sha256:x\"\n"));
    }

    // mutations: the trap removed; --rm dropped; the wait cut to 60; dotnet called directly (not through DOTNET)
    [Fact]
    public void The_postgres_tests_script_runs_the_image_throwaway_waits_and_stops_it()
    {
        var script = Script();
        Assert.StartsWith("#!/usr/bin/env bash\n", script);
        Assert.Contains("\nset -euo pipefail\n", script);
        Assert.Contains("docker run --rm -d -p \"127.0.0.1:${port}:5432\"", script);
        Assert.Contains("\nport=55432\n", script);
        Assert.Contains("\ntrap 'docker stop \"$container\" > /dev/null' EXIT\n", script);
        Assert.Contains("for _ in $(seq 1 120); do", script);
        Assert.Contains("pg_isready -h 127.0.0.1", script);
        Assert.Contains("\nexport PACKMOAT_TEST_POSTGRES=", script);
        Assert.Contains("\n\"${DOTNET:-dotnet}\" test \"$dotnet_dir/Packmoat.sln\" --filter Category=Postgres \"$@\"\n", script);
        Assert.All(script.Split('\n').Where(l => l.Contains("password=\"", StringComparison.Ordinal) || l.Contains("Password=", StringComparison.Ordinal)),
            l => Assert.Contains("gitleaks:allow", l));
    }

    // ---- The image's PostgreSQL smoke, on the services' image, run where the image is built and where it is published.

    private static string SmokeScript() =>
        File.ReadAllText(Path.Combine(CoreRoot(), ".github", "scripts", "image-postgres-smoke.sh")).Replace("\r\n", "\n");

    // mutations: the smoke on another digest; its step dropped from dotnet.yml or core-image.yml; the trap that removes its containers removed;
    // the superuser refusal or the app role's grants left out
    [Fact]
    public void The_image_postgres_smoke_runs_the_services_image_where_the_image_is_built_and_published()
    {
        var script = SmokeScript();
        var dotnet = Workflows().Single(w => w.Name == "dotnet.yml").Text.Replace("\r\n", "\n");
        var service = PostgresService.Check(dotnet, "dotnet").Image!;
        Assert.Equal(service, Regex.Match(script, @"(?m)^postgres=""([^""]+)""").Groups[1].Value);
        Assert.StartsWith("#!/usr/bin/env bash\n", script);
        Assert.Contains("\nset -euo pipefail\n", script);
        Assert.Contains("docker rm -f \"${server}\" \"${db}\"", script[..script.IndexOf("docker run", StringComparison.Ordinal)]);   // the trap, before any container
        Assert.Contains("admin pm_owner db migrate --grant-to pm_app", script);
        Assert.Contains("run_server pm_app", script);
        Assert.Contains("run_server postgres", script);
        Assert.Contains("is not safe to serve from. Refusing to start", script);
        Assert.Contains("run: .github/scripts/image-postgres-smoke.sh packmoat-core:ci\n", dotnet);
        var publisher = Workflows().Single(w => w.Name == Publisher).Text.Replace("\r\n", "\n");
        var smoke = publisher.IndexOf("image-postgres-smoke.sh packmoat-core:smoke", StringComparison.Ordinal);
        Assert.True(smoke > publisher.IndexOf("port-smoke.sh packmoat-core:smoke", StringComparison.Ordinal) && smoke < publisher.IndexOf("cosign sign", StringComparison.Ordinal),
            "the published image's PostgreSQL smoke must run after the PORT smoke and before the image is signed");
    }
}
