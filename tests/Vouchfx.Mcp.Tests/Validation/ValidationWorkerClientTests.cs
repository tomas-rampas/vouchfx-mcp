using System.Diagnostics;
using Vouchfx.Mcp.Validation;

namespace Vouchfx.Mcp.Tests.Validation;

/// <summary>
/// Covers <see cref="ValidationWorkerClient"/> directly: the process-isolation boundary
/// <c>validate_suite</c> now runs through. Every call here spawns a REAL child process (see
/// <see cref="ValidationWorkerClient"/>'s remarks on <c>ResolveWorkerLaunch</c> — its
/// executable-resolution logic correctly launches the real, built <c>Vouchfx.Mcp.dll</c> via
/// <c>dotnet</c> even when called from this test host), so these tests assume the solution was
/// already built at the same configuration as this test run.
/// </summary>
/// <remarks>
/// The full end-to-end MCP-level proof — including the production 10-second
/// <see cref="ValidationWorkerClient.DefaultTimeout"/> and "the server stays responsive
/// afterwards" — lives in <c>RealToolsMcpTests</c> alongside the other <c>validate_suite</c>
/// coverage. These tests instead use a short, explicit <c>timeout</c> override so the
/// timeout/kill mechanism itself can be proven quickly and deterministically.
/// </remarks>
public class ValidationWorkerClientTests
{
    // ── The definitive regression: the Scanner-hang shape, via the real spawn path ─────────────

    [Fact]
    public async Task ValidateAsync_DegenerateHangShape_ReturnsValidationTimeoutAndConfirmsTheWorkerProcessExited()
    {
        // The exact degenerate shape found during YamlSafetyGuard's Scanner-based hardening: a
        // scalar "a: b" immediately followed by a MORE-indented "a: b". This does not fail fast —
        // it drives YamlDotNet's Scanner itself into an unbounded, ~100%-CPU spin with no
        // cooperative cancellation point anywhere in its loop. No in-process guard or
        // CancellationToken can recover from that; only killing the OS process that is spinning
        // can, which is exactly what this proves.
        const string degenerateHangShape = "a: b\n  a: b\n";
        var suitePath = WriteTempSuite(degenerateHangShape);

        try
        {
            var shortTimeout = TimeSpan.FromSeconds(2);
            var stopwatch = Stopwatch.StartNew();

            // AnalyseAsyncForTesting is the internal-only test seam (see its remarks): it captures
            // the worker's OS process ID without adding that observability to the public
            // AnalyseAsync surface, so "no orphan" below can be verified DIRECTLY against the OS,
            // not merely inferred from how long the call took.
            int? capturedPid = null;
            var result = await ValidationWorkerClient.AnalyseAsyncForTesting(
                SuiteSource.FromPath(suitePath),
                ValidationLevel.Schema,
                shortTimeout,
                pid => capturedPid = pid,
                CancellationToken.None);

            stopwatch.Stop();

            Assert.False(result.Valid);
            var error = Assert.Single(result.Errors);
            Assert.Equal("VFX-E-1150", error.Code);

            // Proves the timeout actually elapsed and the worker was killed at (not well before,
            // and not well after) the requested bound — not that some unrelated fast-fail path
            // happened to also return this same error code.
            Assert.True(
                stopwatch.Elapsed >= shortTimeout,
                $"Expected the call to take at least the {shortTimeout.TotalSeconds}s timeout, took {stopwatch.Elapsed}.");
            Assert.True(
                stopwatch.Elapsed < shortTimeout + TimeSpan.FromSeconds(8),
                $"Expected the call to return soon after the {shortTimeout.TotalSeconds}s timeout " +
                $"(the worker should have been killed promptly), took {stopwatch.Elapsed}.");

            // THE definitive proof of "no orphan": the worker process the client itself started is
            // actually gone at the OS level, not merely assumed gone because enough time passed.
            Assert.NotNull(capturedPid);
            Assert.True(
                IsProcessGone(capturedPid!.Value),
                $"Expected the killed worker process (PID {capturedPid}) to have exited, but the OS " +
                "still reports it as running.");

            // The defining property under test: the CALLER (this test process) was never blocked
            // by the hung child — it is free to make another call immediately.
            var followUpPath = WriteTempSuite("""
                steps:
                  - id: check-health
                    type: http.rest
                    target: orders-api
                    method: GET
                    path: /health
                """);
            try
            {
                var followUpResult = await ValidationWorkerClient.ValidateAsync(
                    followUpPath, workspace: null, timeout: TimeSpan.FromSeconds(10));
                Assert.True(followUpResult.Valid);
            }
            finally
            {
                File.Delete(followUpPath);
            }
        }
        finally
        {
            File.Delete(suitePath);
        }
    }

    /// <summary>
    /// Whether the OS confirms process <paramref name="pid"/> has exited: either it no longer
    /// exists at all (<see cref="Process.GetProcessById(int)"/> throws), or it exists but reports
    /// <see cref="Process.HasExited"/>.
    /// </summary>
    private static bool IsProcessGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            // No process with this ID exists any more — the original worker is gone. (PID reuse
            // by an unrelated process within this test's short window is not a realistic concern.)
            return true;
        }
    }

    // ── Fast, in-process rejects: no worker is ever spawned for these ──────────────────────────

    [Fact]
    public async Task ValidateAsync_MissingFile_ReturnsFileNotFoundQuicklyWithoutSpawningAWorker()
    {
        var missingPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.e2e.yaml");
        var stopwatch = Stopwatch.StartNew();

        var result = await ValidationWorkerClient.ValidateAsync(missingPath, workspace: null);

        stopwatch.Stop();

        Assert.False(result.Valid);
        var error = Assert.Single(result.Errors);
        Assert.Equal("VFX-E-1002", error.Code);

        // A spawned dotnet child process takes materially longer than a pure in-process check —
        // this generous bound (well under any plausible process-start time, let alone the
        // 10-second default worker timeout) is only reachable if CheckFastRejects short-circuited
        // before ResolveWorkerLaunch/Process.Start ever ran.
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(3),
            $"Expected the fast-reject path (no process spawn) to complete quickly, took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task ValidateAsync_UncPath_ReturnsInvalidPathQuicklyWithoutSpawningAWorker()
    {
        var stopwatch = Stopwatch.StartNew();

        var result = await ValidationWorkerClient.ValidateAsync(
            @"\\attacker-host\share\suite.e2e.yaml", workspace: null);

        stopwatch.Stop();

        Assert.False(result.Valid);
        var error = Assert.Single(result.Errors);
        Assert.Equal("VFX-E-1001", error.Code);

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(3),
            $"Expected the fast-reject path (no process spawn) to complete quickly, took {stopwatch.Elapsed}.");
    }

    // ── A crashing/deep-nesting input must never hang the parent, even via the real worker ────

    [Fact]
    public async Task ValidateAsync_DeeplyNestedFlowBracketFile_ReturnsTooDeepThroughTheWorkerWithoutHanging()
    {
        // The crash shape from the security review (a native stack overflow on YamlDotNet 16.3.0, a
        // catchable exception on 18.1.2). The worker's
        // own YamlSafetyGuard (running the Scanner-based depth bound — safe against this proven
        // shape, see YamlSafetyGuard's remarks) must reject it well within the timeout, and this
        // call must return promptly either way: if the guard somehow failed to catch it, the
        // worker process itself would be the one to crash/hang, which ValidateAsync must still
        // resolve to a structured result (too-deep on success, validation-timeout/
        // validation-worker-failed if the worker itself misbehaved) rather than hanging this test.
        //
        // Newline-separated brackets (one per line), not a single 40,000-char line: still 20,000
        // deep (a newline in flow context is whitespace), but every line is under the per-line cap,
        // so the nesting guard (VFX-D-1104) is exercised rather than the #71 line-length guard
        // (VFX-D-1107) that now runs ahead of it.
        var suitePath = WriteTempSuite(
            string.Concat(Enumerable.Repeat("[\n", 20_000)) + string.Concat(Enumerable.Repeat("]\n", 20_000)));

        try
        {
            var result = await ValidationWorkerClient.ValidateAsync(suitePath, workspace: null, timeout: TimeSpan.FromSeconds(10));

            Assert.False(result.Valid);
            var error = Assert.Single(result.Errors);
            Assert.Equal("VFX-D-1104", error.Code);
        }
        finally
        {
            File.Delete(suitePath);
        }
    }

    // ── US-S2-02: the inline-`yaml` source crosses the SAME boundary, with the same defences ──────
    //
    // Deliberately extensions of THIS class rather than a parallel inline-only suite: the property
    // under test is that the inline source is not a second, weaker path but the same one with a
    // different transport (stdin instead of a filename — ValidationWorkerClient.WriteStandardInputAsync
    // does the writing, and ValidationWorkerProtocol.InlineYamlArgument's remarks record why stdin
    // was chosen over a scratch file). A separate suite would let the two drift; sitting beside the
    // path-based cases makes any divergence visible.

    [Fact]
    public async Task AnalyseAsync_InlineYaml_ValidatesThroughTheSameWorkerAndReturnsASummary()
    {
        var analysis = await ValidationWorkerClient.AnalyseAsync(
            SuiteSource.FromInlineYaml("""
                steps:
                  - id: check-health
                    type: http.rest
                    target: orders-api
                    method: GET
                    path: /health
                    capture:
                      status: "$.status"
                  - id: assert-row
                    type: db-assert.postgres
                    target: orders-db
                    query: "SELECT 1"
                    expect:
                      rowCount: 1
                """),
            ValidationLevel.Full,
            workspace: null,
            timeout: TimeSpan.FromSeconds(20));

        Assert.True(analysis.Valid, string.Join("; ", analysis.Errors.Select(e => $"{e.Code} {e.Message}")));

        var summary = Assert.IsType<SuiteSummary>(analysis.Summary);
        Assert.Equal(2, summary.Steps);
        Assert.Contains("status", summary.Captures);

        // At level "full" US-S2-03's rules run, and this suite has real authoring smells (no
        // environment block, an unused capture). They are all warnings and info, which is why
        // `Valid` above is still true — the one severity that flips it is "error", and only
        // VFX-D-1207 carries it. What matters at THIS boundary is that the channel crossed the
        // worker's stdout pipe and deserialised through Diagnostic's validating constructor.
        Assert.NotEmpty(analysis.SemanticDiagnostics);
        Assert.Contains(analysis.SemanticDiagnostics, d => d.Code == "VFX-D-1204");
        Assert.DoesNotContain(analysis.SemanticDiagnostics, d => d.Severity == "error");
    }

    [Fact]
    public async Task AnalyseAsync_InlineDegenerateHangShape_ReturnsValidationTimeoutAndConfirmsTheWorkerProcessExited()
    {
        // Gherkin scenario 4, and the whole point of routing inline YAML through the worker: the
        // exact 12-byte Scanner-spin shape (see the path-based test at the top of this class) is
        // just as uninterruptible when it arrives as an inline string, so inline input gets no
        // exemption — same wall clock, same whole-tree kill, same structured timeout result.
        const string degenerateHangShape = "a: b\n  a: b\n";
        var shortTimeout = TimeSpan.FromSeconds(2);
        var stopwatch = Stopwatch.StartNew();

        int? capturedPid = null;
        var analysis = await ValidationWorkerClient.AnalyseAsyncForTesting(
            SuiteSource.FromInlineYaml(degenerateHangShape),
            ValidationLevel.Full,
            shortTimeout,
            pid => capturedPid = pid,
            CancellationToken.None);

        stopwatch.Stop();

        Assert.False(analysis.Valid);
        var error = Assert.Single(analysis.Errors);
        Assert.Equal("VFX-E-1150", error.Code);
        Assert.Null(analysis.Summary);

        Assert.True(
            stopwatch.Elapsed >= shortTimeout,
            $"Expected the call to take at least the {shortTimeout.TotalSeconds}s timeout, took {stopwatch.Elapsed}.");
        Assert.True(
            stopwatch.Elapsed < shortTimeout + TimeSpan.FromSeconds(8),
            $"Expected the call to return soon after the {shortTimeout.TotalSeconds}s timeout, took {stopwatch.Elapsed}.");

        Assert.NotNull(capturedPid);
        Assert.True(
            IsProcessGone(capturedPid!.Value),
            $"Expected the killed worker process (PID {capturedPid}) to have exited, but the OS " +
            "still reports it as running.");
    }

    /// <summary>
    /// <b>Issue #85 across the real process boundary, in both directions.</b> Comment detection runs
    /// in the CHILD (behind the same <c>YamlSafetyGuard</c> hardening as the parse), so the answer
    /// has to survive serialisation, the pipe, and deserialisation to reach a host. The in-process
    /// pipeline tests cannot see that: <c>commentsDropped</c> is written by an <c>init</c> accessor
    /// rather than a constructor parameter, which is exactly the shape a JSON round-trip can silently
    /// drop — it would come back <see langword="false"/> for every suite and the comment-free half of
    /// the fix would still look perfect.
    /// </summary>
    [Theory]
    [InlineData("# what this suite is for\nmetadata:\n  name: c\n  owner: platform\nsteps:\n  - id: a\n    type: http.rest\n", true)]
    [InlineData("metadata:\n  name: c\n  owner: platform\nsteps:\n  - id: a\n    type: http.rest\n", false)]
    public async Task NormaliseAsync_CarriesThePerDocumentCommentFactBackFromTheWorker(
        string yaml, bool expectedCommentsDropped)
    {
        var normalisation = await ValidationWorkerClient.NormaliseAsync(
            SuiteSource.FromInlineYaml(yaml),
            ValidationLevel.Full,
            normalise: true,
            workspace: null,
            cancellationToken: CancellationToken.None);

        // Anti-vacuity: both cases must actually reach the normalized path, or "false" below would be
        // the no-canonical-text answer rather than the no-comments one.
        Assert.NotNull(normalisation.NormalizedYaml);
        Assert.Null(normalisation.NormalizationRefused);

        Assert.Equal(expectedCommentsDropped, normalisation.CommentsDropped);
    }

    /// <summary>
    /// <c>normalize_suite</c> crosses this boundary through the same single hardened core
    /// (<c>RunWorkerAsync</c>) that every other entry point uses, with <c>normalise</c> changing only
    /// one command-line argument and which type stdout is deserialised as. That is an argument, and
    /// this is the test that makes it a fact: the identical uninterruptible Scanner-spin shape,
    /// driven through <see cref="ValidationWorkerClient.NormaliseAsync"/>, must hit the same wall
    /// clock, the same whole-tree kill, and the same VFX-E-1150 — with no canonical text and no
    /// claimed comment loss to go with it.
    /// </summary>
    [Fact]
    public async Task NormaliseAsync_DegenerateHangShape_GetsTheIdenticalTimeoutHardening()
    {
        const string degenerateHangShape = "a: b\n  a: b\n";
        var shortTimeout = TimeSpan.FromSeconds(2);
        var stopwatch = Stopwatch.StartNew();

        var normalisation = await ValidationWorkerClient.NormaliseAsync(
            SuiteSource.FromInlineYaml(degenerateHangShape),
            ValidationLevel.Full,
            normalise: true,
            workspace: null,
            timeout: shortTimeout,
            cancellationToken: CancellationToken.None);

        stopwatch.Stop();

        Assert.False(normalisation.Validation.Valid);
        Assert.Equal("VFX-E-1150", Assert.Single(normalisation.Validation.Errors).Code);
        Assert.Null(normalisation.Validation.Summary);

        // A timed-out worker produced nothing, so there is nothing to have lost and nothing to have
        // refused — the three normalization fields must not imply otherwise.
        Assert.Null(normalisation.NormalizedYaml);
        Assert.False(normalisation.CommentsDropped);
        Assert.Null(normalisation.NormalizationRefused);

        Assert.True(
            stopwatch.Elapsed >= shortTimeout,
            $"Expected the call to take at least the {shortTimeout.TotalSeconds}s timeout, took {stopwatch.Elapsed}.");
        Assert.True(
            stopwatch.Elapsed < shortTimeout + TimeSpan.FromSeconds(8),
            $"Expected the call to return soon after the {shortTimeout.TotalSeconds}s timeout, took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task AnalyseAsync_InlineDeeplyNestedFlowBrackets_IsRejectedByTheSameNestingBound()
    {
        // Newline-separated brackets (one per line): still 20,000 deep, but every line under the
        // per-line cap, so this exercises the nesting bound (VFX-D-1104) rather than the #71
        // line-length guard (VFX-D-1107) that now precedes it. See the file-based sibling above.
        var analysis = await ValidationWorkerClient.AnalyseAsync(
            SuiteSource.FromInlineYaml(
                string.Concat(Enumerable.Repeat("[\n", 20_000)) + string.Concat(Enumerable.Repeat("]\n", 20_000))),
            ValidationLevel.Full,
            workspace: null,
            timeout: TimeSpan.FromSeconds(20));

        Assert.False(analysis.Valid);
        var error = Assert.Single(analysis.Errors);
        Assert.Equal("VFX-D-1104", error.Code);
    }

    [Fact]
    public async Task AnalyseAsync_InlineYamlOverTheSizeCap_IsRejectedWithoutSpawningAWorker()
    {
        // The inline analogue of CheckFastRejects: counting bytes never hands text to YamlDotNet,
        // so it needs no worker — and refusing to stream megabytes into a child that would only
        // reject them anyway is the same short-circuit the path source already gets. Not an
        // exemption: the worker still runs the identical check on everything that does reach it.
        var oversized = new string('x', (int)YamlSafetyGuard.MaxSuiteSizeBytes + 1);
        var stopwatch = Stopwatch.StartNew();

        var analysis = await ValidationWorkerClient.AnalyseAsync(
            SuiteSource.FromInlineYaml(oversized), ValidationLevel.Full, workspace: null);

        stopwatch.Stop();

        Assert.False(analysis.Valid);
        var error = Assert.Single(analysis.Errors);
        Assert.Equal("VFX-D-1103", error.Code);

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(3),
            $"Expected the fast-reject path (no process spawn) to complete quickly, took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task AnalyseAsync_InlineYamlAtSemanticLevel_SkipsSchemaEvaluationAcrossTheWorkerBoundary()
    {
        // Gherkin scenario 3, at the boundary: the level token has to survive the process hop, or
        // the tool would silently fall back to the default.
        const string schemaViolating = """
            steps:
              - id: incomplete-http
                type: http.rest
                target: orders-api
            """;

        var schemaLevel = await ValidationWorkerClient.AnalyseAsync(
            SuiteSource.FromInlineYaml(schemaViolating), ValidationLevel.Schema, workspace: null,
            timeout: TimeSpan.FromSeconds(20));
        var semanticLevel = await ValidationWorkerClient.AnalyseAsync(
            SuiteSource.FromInlineYaml(schemaViolating), ValidationLevel.Semantic, workspace: null,
            timeout: TimeSpan.FromSeconds(20));

        Assert.False(schemaLevel.Valid);
        Assert.NotEmpty(schemaLevel.Errors);

        Assert.True(semanticLevel.Valid);
        Assert.Empty(semanticLevel.Errors);

        // The schema pass genuinely did not run at level "semantic" — the same document is
        // schema-invalid one call up. The semantic pass DID run and had things to say, which is
        // what makes the empty `errors` above evidence of skipping rather than of cleanliness.
        Assert.NotEmpty(semanticLevel.SemanticDiagnostics);
    }

    [Fact]
    public async Task AnalyseAsync_InlineYamlWithNonAsciiContent_CrossesTheBoundaryByteFaithfully()
    {
        // The stdin transport pins UTF-8 on both ends (ValidationWorkerClient's
        // StandardInputEncoding and Program.cs's ReadInlineYaml). Without that, .NET writes and
        // reads a redirected stdin in the OEM code page on Windows, and every non-ASCII character
        // below would be best-fit mapped or replaced with '?' BEFORE validation — silently
        // validating text the caller never sent. The capture name is the probe because it comes
        // back out in the summary, so a corrupted byte fails as an inequality rather than only as a
        // schema error that might be explained away.
        const string identifier = "ordenId-café-注文";

        var analysis = await ValidationWorkerClient.AnalyseAsync(
            SuiteSource.FromInlineYaml($$"""
                metadata:
                  name: "Suite naïve — précis 注文"
                  owner: "plataforma"
                steps:
                  - id: crear-pedido
                    type: http.rest
                    target: orders-api
                    method: GET
                    path: /pedidos/{{{identifier}}}
                    capture:
                      {{identifier}}: "$.id"
                """),
            ValidationLevel.Full,
            workspace: null,
            timeout: TimeSpan.FromSeconds(20));

        Assert.True(analysis.Valid, string.Join("; ", analysis.Errors.Select(e => $"{e.Code} {e.Message}")));

        var summary = Assert.IsType<SuiteSummary>(analysis.Summary);
        Assert.Equal([identifier], summary.Captures);
        Assert.Equal([identifier], summary.Placeholders);
    }

    private static string WriteTempSuite(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.e2e.yaml");
        File.WriteAllText(path, content);
        return path;
    }
}
