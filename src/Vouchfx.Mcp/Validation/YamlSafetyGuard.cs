using System.Text;
using Vouchfx.Mcp.Contracts;
using YamlDotNet.Core;
using YamlDotNet.Core.Tokens;

namespace Vouchfx.Mcp.Validation;

/// <summary>
/// Rejects untrusted <c>.e2e.yaml</c> text that could crash the whole server process, entirely by
/// inspecting the text — before <see cref="YamlToJsonConverter"/> (or any other YamlDotNet entry
/// point that builds an object graph) ever sees a byte of it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a pre-parse guard, not a try/catch (B1).</b> The two attack vectors below are bounded by
/// inspecting the text, before any object graph is built. Whether the library itself would survive
/// them depends on its version. On YamlDotNet 18.1.2, the version this project loads, excessive depth
/// is a catchable exception; on 16.3.0, which the pinned engine 1.4.0 uses, it is a native stack
/// overflow that no try/catch can handle. Alias expansion is unbounded on both. The guard does not
/// rely on either behaviour: the depth result has changed with every move of the library so far.
/// Separately, the per-line length cap (see <see cref="MaxLineLength"/>) defends the guard's OWN
/// <c>Scanner</c> against a tokeniser pathology that no library setting addresses.
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Deep nesting.</b> A document with thousands of nested flow brackets, block-sequence indicators
/// or indentation levels drives YamlDotNet's recursive descent deep.
/// <para>
/// <b>What the library does, measured 2026-12-30</b> with one child process per depth. Each pair is
/// the last depth that completes and the first that fails, in levels as this guard counts them. The
/// pairs are for a scalar in the innermost collection; an empty innermost collection reaches one level
/// more (on 18.1.2 nested empty flow sequences complete at 100 and fail at 101):
/// <list type="bullet">
/// <item><description><b>Ordinary nesting</b> (nested flow collections, block mappings,
/// <c>- - -</c>), 18.1.2: 99 / 100 for all four consumers. <c>Deserializer.Deserialize</c>
/// (<see cref="YamlToJsonConverter"/>) throws <c>MaximumRecursionLevelReachedException</c>;
/// <c>YamlStream.Load</c> (<see cref="YamlLineResolver.TryParseYamlRoot"/>) throws
/// <see cref="InvalidOperationException"/>, and so do load plus save and <c>YamlNode.Equals</c>, which
/// have to load first.</description></item>
/// <item><description><b>The two shapes this guard undercounts</b> (an indentless sequence and a
/// single-pair flow mapping, see below), 18.1.2: 49 / 50, with the same exceptions. That pair is for a
/// document that consists only of the shape; a single-pair chain under a mapping key loads at 50 and
/// fails at 51.</description></item>
/// <item><description><b>16.3.0, for comparison</b>: a native stack overflow that ends the process.
/// Nested flow: 880 / 900 for the deserializer and 3000 / 3800 (a coarse grid) for the other three.
/// The two undercounted shapes: 458 / 465 for the deserializer and 1553 / 1561 for
/// <c>YamlStream.Load</c>. These are points where the native stack happened to run out, not library
/// constants.</description></item>
/// </list>
/// No depth tried on 18.1.2, up to 20 000, ended the process.
/// </para>
/// <para>
/// <b>What the cap of 64 means against those limits.</b> <see cref="MaxNestingDepth"/> is below the
/// library limit for ordinary nesting (about 100) and above it for the two undercounted shapes (about
/// 50). In that gap the library's refusal is an ordinary, catchable failure that
/// <see cref="SuiteValidator"/> reports as <c>VFX-D-1102</c>, where the guard itself would have
/// reported <c>VFX-D-1104</c>.
/// </para>
/// <para>
/// <b>64 is where the guard refuses, not a depth a suite can use.</b> The converter runs next, and its
/// JSON serialiser refuses a value nested inside 50 or more real levels on both library versions (an
/// empty innermost collection is refused from 51): about 50 as this guard counts for ordinary nesting,
/// and about 25 for the two undercounted shapes. Such a suite is refused with <c>VFX-D-1102</c>.
/// Measured 2026-12-30 through the real worker, with and without normalisation: 24 shapes at 11 depths
/// each gave exit 0 every time.
/// </para>
/// <para>
/// <b>History.</b> On 18.1.0 the deserializer threw at about 130 levels, and <c>YamlStream.Load</c> had
/// no limit up to the 400 levels tried. On 16.3.0 (2026-09-12 to 2026-12-30) neither had a limit, and
/// this cap was the only barrier against the crash. On 18.1.2 the limit is back, at about 100. The cap
/// did not change through any of this.
/// </para>
/// </description></item>
/// <item><description>
/// <b>"Billion laughs".</b> A handful of YAML anchors, each aliased multiple times by the next,
/// expands a tiny file into an enormous one once <c>SerializerBuilder().JsonCompatible().Serialize()</c>
/// re-expands every alias in full (aliases MUST re-expand in JSON — JSON has no equivalent of a
/// YAML alias). Re-measured on 18.1.2 (2026-12-30): 236 bytes become 28,249,440 characters, and a few
/// more levels reach gigabytes. <b>This is the vector that cannot be handled after the fact on any
/// version:</b> the blow-up is memory exhaustion during re-serialisation, not a catchable exception.
/// <para>
/// 18.1.2 does offer <c>DeserializerBuilder.WithMaximumRecursion(int)</c>, which 16.3.0 had only on the
/// serialiser builders. It limits depth, not the number of aliases or the size they expand to, so
/// counting raw anchor/alias tokens before parsing remains the only available defence.
/// </para>
/// </description></item>
/// </list>
/// <para>
/// <b>History — why nesting depth is now bounded via YamlDotNet's own Scanner, not a hand-rolled
/// character scan.</b> Four rounds of adversarial review found four successive gaps in an
/// earlier, hand-rolled character-by-character depth scan: it tracked block-indentation depth and
/// flow-bracket depth as two independent maxima instead of a combined total; it had no case at all
/// for YAML's compact block-sequence-chaining notation (<c>- - - x</c>); and each fix raised the
/// obvious next question of what OTHER YAML nesting construct (e.g. <c>?</c> complex mapping
/// keys) the hand-rolled scan might still be missing, since it re-implemented YAML's block/flow
/// grammar by hand rather than delegating to YamlDotNet. Rather than continue patching
/// construct-by-construct, <see cref="ComputeMaxNestingDepth"/> now consumes YamlDotNet's own
/// low-level <c>Scanner</c> — a tokeniser, NOT the recursive-descent <c>Parser</c> — and counts
/// <c>BlockSequenceStart</c>/<c>BlockMappingStart</c>/<c>FlowSequenceStart</c>/<c>FlowMappingStart</c>
/// tokens against their matching <c>BlockEnd</c>/<c>FlowSequenceEnd</c>/<c>FlowMappingEnd</c>
/// tokens. This leaves the recognition of YAML grammar (block sequences, compact chaining,
/// <c>?</c> complex keys, flow collections, indentation) to YamlDotNet itself.
/// <para>
/// <b>Two shapes are still undercounted, on 16.3.0 and 18.1.2 alike.</b> For an indentless sequence
/// (<c>k:</c> followed by <c>- k:</c> in the same column) and for a single-pair flow mapping
/// (<c>[a: [a: x]]</c>) the Scanner emits no start token for the inner collection, so this guard counts
/// one level where the library counts two. An earlier version of this remark said that no construct
/// could be missed; that was wrong. A sweep of 24 shapes on 18.1.2 (2026-12-30), among them explicit
/// keys, collections used as keys, tagged nodes and alias chains, found no undercount outside these two and
/// their variants. An uncounted collection always sits inside a counted one, so the count is never less
/// than half of the real depth (inferred from the grammar, and consistent with the sweep).
/// </para>
/// <para>
/// <b>The Scanner alone is safe on deeply nested input.</b> It is a flat tokeniser, not a recursive
/// descent. Re-measured on 18.1.2 (2026-12-30), it tokenises 2000-deep versions of the three attack
/// shapes (nested flow brackets, block indentation, compact dash-chains) in 81 ms / 70 ms / 10 ms. Its
/// known weakness is a different one: a few malformed or over-long inputs make it spin, which is what
/// <see cref="MaxLineLength"/> and the worker process's timeout are for.
/// </para>
/// Anchor/alias counting is unaffected by this
/// change and remains the simpler, lower-risk hand-rolled scan in <see cref="CountAnchorsAndAliases"/>
/// — it was never the subject of an adversarial finding across all four review rounds.
/// </para>
/// </remarks>
public static class YamlSafetyGuard
{
    /// <summary>
    /// Maximum accepted suite size, in UTF-8 bytes. Real <c>.e2e.yaml</c> suites are small,
    /// hand-authored documents — even a large, multi-step suite is well under 100 KB, so this 2 MB
    /// cap still leaves 20x+ headroom over any plausible legitimate suite. Headroom is not what sets
    /// the cap, though: it was chosen, from measurements on one reference host (2026-09-05, YamlDotNet
    /// 18.1.0), so that an admitted suite can also be validated within
    /// <see cref="ValidationWorkerClient.DefaultTimeout"/> (10 s); a slower host can still exceed that.
    /// The earlier 5 MB value got this budget reconciliation wrong (issue #73). A file over the cap is
    /// still rejected by its length alone, before <c>File.ReadAllText</c> (or this guard's own scan)
    /// ever has to process it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why 2 MB and not the former 5 MB — a size cap must reconcile with the time budget, not
    /// just with headroom.</b> The isolated validation worker (<see cref="ValidationWorkerClient"/>)
    /// kills any validation that outruns its 10 s wall clock and reports VFX-E-1150. A 5 MB cap
    /// admitted suites the worker could not finish inside that budget: a worst-case uniform
    /// <c>http.rest</c> suite near the old 5 MB cap (~31.5 k steps, ~5.15 MB) took ~12.5-12.8 s to
    /// validate and ~14+ s with
    /// normalization (issue #73's measurement), so a guard-ADMITTED suite was killed at the wall
    /// clock and surfaced as VFX-E-1150 on EVERY validation — an admitted input that could never
    /// pass. The cap must therefore sit where the worst-case admitted suite completes BOTH
    /// <c>validate --level=full</c> AND the slower <c>--normalize</c> path within the budget, not
    /// merely where headroom is generous.
    /// </para>
    /// <para>
    /// <b>Verified by measurement on this host</b> (Release build, current engine pin, 2026-09-05):
    /// driving the real <c>--validate-worker</c> over uniform <c>http.rest</c> suites, the size/time
    /// curve is near-linear across 0.5-3 MB, and normalization is the binding (slower) path
    /// throughout — 0.5 MB ≈ 2.6 s normalize, 3 MB ≈ 9.6 s normalize. A worst-case uniform suite AT
    /// this 2 MB cap validates in a median 6.5 s at <c>--level=full</c> and 7.0 s WITH normalization
    /// (slowest of three normalize runs 7.2 s) — about 70% of the 10 s budget, leaving ~3 s of margin
    /// for the transient-host-load case the VFX-E-1150 documentation names as a timeout cause. 2 MB
    /// is the largest clean round cap whose worst-case normalize stays under ~70-75% of the budget:
    /// 2.5 MB already reaches ~8.6 s normalize (only ~1.4 s margin). <c>DefaultTimeout</c> is
    /// deliberately unchanged — the defect is reconciled by lowering the admitted size, not by
    /// widening the wall clock.
    /// </para>
    /// <para>
    /// <b>Those figures were taken on YamlDotNet 18.1.0.</b> On 2026-12-30 one 2 MB suite of 12 328
    /// <c>http.rest</c> steps ran on both library versions, on one developer host, three runs each: 14.0-15.8 s
    /// on 18.1.2 and 15.0-15.9 s on 16.3.0, and with normalization 17.6-18.7 s and 18.1-21.9 s. The library
    /// move therefore did not make validation slower. It also shows that the margin above belongs to the
    /// host and suite it was measured on: this suite does not fit the budget on that host.
    /// </para>
    /// </remarks>
    public const long MaxSuiteSizeBytes = 2L * 1024 * 1024;

    /// <summary>
    /// Maximum accepted nesting depth, measured as the combined open depth of block sequences,
    /// block mappings, flow sequences, and flow mappings along the same root-to-leaf path (see
    /// <see cref="ComputeMaxNestingDepth"/>). A real <c>.e2e.yaml</c> document is shallow: root
    /// -&gt; <c>steps[]</c> -&gt; step object -&gt; at most one or two further levels (e.g.
    /// <c>expect.row</c>, <c>avro.schema</c>). 64 gives roughly 8-10x headroom over any legitimate
    /// document's structural depth. On YamlDotNet 18.1.2 it is below the library's own limit for
    /// ordinary nesting (about 100) and above it for an indentless sequence or a single-pair flow
    /// mapping (about 50 as counted here), where the result is an ordinary <c>VFX-D-1102</c> refusal
    /// instead of this guard's <c>VFX-D-1104</c>. It is not a usable depth: the YAML-to-JSON conversion
    /// that follows already refuses at about 50 real levels, also with <c>VFX-D-1102</c>. This type's
    /// deep-nesting remark has the measurements.
    /// </summary>
    public const int MaxNestingDepth = 64;

    /// <summary>
    /// Maximum accepted count of YAML anchor (<c>&amp;name</c>) declarations. This DSL has no
    /// documented or actual use for anchors — every fixture and every real suite in this repo
    /// uses zero. The proven "billion laughs" proof of concept needs only a handful of anchor
    /// levels (roughly 8) to reach ~17 MB from 218 bytes; capping at 10 sits just above that
    /// proven shape while leaving a little headroom for a hypothetical, currently nonexistent,
    /// legitimate use.
    /// </summary>
    public const int MaxAnchorCount = 10;

    /// <summary>
    /// Maximum accepted count of YAML alias (<c>*name</c>) references. Exponential expansion
    /// needs many alias REFERENCES, not just anchor definitions — the proven proof of concept's
    /// ~17 MB result comes from each anchor level being aliased several times by the next, so its
    /// total alias count is well above its anchor count. 10 is nowhere near enough for any
    /// meaningful expansion, which is exactly the point.
    /// </summary>
    public const int MaxAliasCount = 10;

    /// <summary>
    /// Maximum accepted length, in characters, of any single line of suite text (a run of
    /// non-<c>\n</c> characters). Unlike the size / nesting / anchor caps above, this one exists to
    /// defend the guard's OWN <see cref="ComputeMaxNestingDepth"/> Scanner, not just the downstream
    /// parse — which is why it MUST run before <see cref="CheckNestingDepth"/> (see
    /// <see cref="Check"/>). YamlDotNet's <c>Scanner</c> tracks every candidate simple key up
    /// to a fixed internal bound of 1024 characters, and a plain-scalar mapping key LONGER than that
    /// turns the tokeniser pathological: a 1024-character key scans in milliseconds, a
    /// 1025-character key does not complete at all (first measured on 18.1.0 as issue #71, unchanged on
    /// 16.3.0, and re-measured unchanged on 18.1.2 on 2026-12-30: 512, 1023 and 1024 characters all
    /// complete, 1025 and 2048 were both still running when killed at 15 s. A suite whose single
    /// mapping key was ~2 KB drove the isolated validation worker past its 10-second wall clock and
    /// was killed at &gt;90 s, surfacing as VFX-E-1150 on EVERY validation of that suite). A giant
    /// unbroken key is a giant unbroken run of non-newline characters on one line, so a per-line
    /// length cap is the natural construct-agnostic bound — and <see cref="CheckLineLength"/>
    /// measures it with a cheap linear character scan, NEVER the Scanner, so this check can never
    /// itself hit the pathology it guards against (the same property that lets it run first).
    /// </summary>
    /// <remarks>
    /// <para>
    /// 512 is half of YamlDotNet's own 1024 simple-key bound — a deliberate 2x margin below the
    /// measured cliff — while sitting far above any legitimate line: the longest line in any real
    /// <c>.e2e.yaml</c> suite in this repo is 78 characters, and the longest line in any YAML file
    /// here at all (a CI workflow) is 228, so 512 clears real content by 2x-6x. Verified safe by
    /// timing: a suite whose longest line is exactly 512 characters scans in single-digit
    /// milliseconds, nowhere near the 1025-character cliff.
    /// </para>
    /// <para>
    /// The hard ceiling is ~1024: a 1024-character key still scans (measured, single-digit ms), and
    /// only a 1025th character tips it over — so 512 is a lever, not a boundary, and ~1000 would be
    /// the safe setting if a legitimate long-value-line false positive ever surfaced. It has not, and
    /// 512 stays: the value-line remedies below make any legitimate long line trivially reformattable,
    /// so the 2x margin costs nothing real while giving a wide buffer against the cliff.
    /// </para>
    /// <para>
    /// Only plain-scalar KEYS trip the Scanner pathology — a 2 KB plain, quoted, or block-scalar
    /// VALUE scans in ~6 ms — but the cap is deliberately construct-agnostic: distinguishing a key
    /// from a value would require the very parse this pre-check exists to avoid. So an over-long
    /// VALUE line is rejected too, exactly as the anchor/alias cap rejects legitimate-but-unusual
    /// anchors. The remedy depends on WHAT the value is, and the two cases are not interchangeable:
    /// <list type="bullet">
    /// <item><description><b>Whitespace-insignificant content</b> (inline JSON, prose) — use a block
    /// scalar (<c>|</c> or <c>&gt;</c>), whose content spreads over short, indented lines.</description></item>
    /// <item><description><b>An opaque, unbreakable single token</b> (base64, a JWT, a hash, a signed
    /// URL) — do NOT use a block scalar: <c>&gt;</c> folds each line break to a SPACE and <c>|</c>
    /// inserts a NEWLINE, both of which silently CHANGE the token's value, so the suite would validate
    /// but carry the wrong payload. The lossless remedy is a DOUBLE-QUOTED scalar with backslash
    /// line-continuation — <c>key: "AAAA\</c> then a newline, indentation, and <c>BBBB"</c> —
    /// which YAML reassembles to exactly <c>AAAABBBB</c> (the escaped break and the continuation
    /// line's leading whitespace are both removed), keeping every physical line under the cap without
    /// altering the value. Verified by round-trip probe on 18.1.0 and 16.3.0, and again on 18.1.2
    /// (2026-12-30): a 650-char opaque token split this way across
    /// multiple lines re-parses byte-for-byte identical for every chunk size (60/100/200) and indent
    /// (2/4) tried, whereas the same token in a <c>&gt;</c> or <c>|</c> block scalar comes back 654 to
    /// 661 characters, depending on the chunk size, because of the inserted
    /// spaces/newlines.</description></item>
    /// </list>
    /// </para>
    /// </remarks>
    public const int MaxLineLength = 512;

    /// <summary>
    /// Runs every guard below, in order (size, then per-line length, then nesting depth, then
    /// anchor/alias counts), and returns the first violation found, or <see langword="null"/> if
    /// <paramref name="yamlText"/> passes all of them and is safe to hand to
    /// <see cref="YamlToJsonConverter"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="CheckLineLength"/> is placed BEFORE <see cref="CheckNestingDepth"/> deliberately
    /// and load-bearingly: <see cref="CheckNestingDepth"/> constructs a YamlDotNet <c>Scanner</c>,
    /// which is itself the thing that hangs on an over-long mapping key (see
    /// <see cref="MaxLineLength"/>). The line-length scan is a pure character scan that cannot hang,
    /// so it must get the first look at that shape and reject it before the Scanner ever runs.
    /// </remarks>
    public static SuiteValidationError? Check(string yamlText)
    {
        return CheckSize(yamlText)
            ?? CheckLineLength(yamlText)
            ?? CheckNestingDepth(yamlText)
            ?? CheckAnchorsAndAliases(yamlText);
    }

    public static SuiteValidationError? CheckSize(string yamlText)
    {
        var byteCount = Encoding.UTF8.GetByteCount(yamlText);
        if (byteCount <= MaxSuiteSizeBytes)
        {
            return null;
        }

        return new SuiteValidationError(
            VfxCodeCatalogue.SuiteFileTooLarge,
            null,
            $"The suite is {byteCount:N0} bytes, which exceeds the {MaxSuiteSizeBytes:N0}-byte limit.",
            null,
            null);
    }

    /// <summary>
    /// Rejects text containing any single line longer than <see cref="MaxLineLength"/> characters,
    /// via a single linear character scan with no recursion and no YamlDotNet involvement — the
    /// defence against the over-long-mapping-key Scanner pathology described on
    /// <see cref="MaxLineLength"/>. A carriage return (<c>\r</c>) is treated as part of a CRLF line
    /// ending rather than line content, so a CRLF-encoded suite's lines measure identically to an
    /// LF-encoded one's (the same CRLF-insensitivity the rest of the validation pipeline relies on).
    /// Only <c>\n</c> resets the line counter: a lone <c>\r</c> (classic-Mac line ending) is treated
    /// as non-breaking, so a <c>\r</c>-delimited document is measured as one long line and may be
    /// over-rejected. That is deliberate and safe in one direction only — it rejects MORE, never
    /// fewer, documents, so it can never let an over-long line reach the Scanner; a genuine
    /// <c>\r</c>-only suite is vanishingly unlikely here and would fail the YAML parse regardless.
    /// </summary>
    /// <remarks>
    /// Early-exits the instant a line crosses the limit rather than scanning to the end of the
    /// document. For a REJECTING input the worst case is therefore <see cref="MaxLineLength"/> + 1
    /// characters of the first offending line — mirroring <see cref="ComputeMaxNestingDepth"/>'s early
    /// exit. An ACCEPTING document has no early exit and is scanned in full, but that is still a single
    /// linear O(n) character pass bounded by <see cref="MaxSuiteSizeBytes"/> (which <see cref="Check"/>
    /// enforces first), so the work this pre-check does is bounded on every input, hostile or not.
    /// </remarks>
    public static SuiteValidationError? CheckLineLength(string yamlText)
    {
        var lineLength = 0;
        foreach (var c in yamlText)
        {
            switch (c)
            {
                case '\n':
                    lineLength = 0;
                    continue;

                case '\r':
                    continue;
            }

            lineLength++;
            if (lineLength > MaxLineLength)
            {
                return new SuiteValidationError(
                    VfxCodeCatalogue.SuiteLineTooLong,
                    null,
                    $"The suite contains a line longer than the {MaxLineLength:N0}-character " +
                    "per-line limit. An over-long single line — most often a huge unbroken mapping " +
                    "key — can drive the YAML tokeniser pathological, so it is rejected before the " +
                    "suite is parsed. Break the content across multiple lines. For a long " +
                    "whitespace-insignificant value (inline JSON or prose) use a block scalar (| or " +
                    ">). For an opaque unbreakable token (base64, a JWT, a hash, a signed URL) do NOT " +
                    "use a block scalar — it would alter the value — but a double-quoted scalar with " +
                    "backslash line-continuation (key: \"AAAA\\<newline> BBBB\") reassembles to the " +
                    "exact original value.",
                    null,
                    null);
            }
        }

        return null;
    }

    public static SuiteValidationError? CheckNestingDepth(string yamlText)
    {
        var depth = ComputeMaxNestingDepth(yamlText);
        if (depth <= MaxNestingDepth)
        {
            return null;
        }

        return new SuiteValidationError(
            VfxCodeCatalogue.SuiteNestingTooDeep,
            null,
            $"The suite nests at least {depth:N0} levels deep (block sequences, block mappings, " +
            $"and flow collections combined), which exceeds the {MaxNestingDepth:N0}-level limit.",
            null,
            null);
    }

    public static SuiteValidationError? CheckAnchorsAndAliases(string yamlText)
    {
        var (anchorCount, aliasCount) = CountAnchorsAndAliases(yamlText);
        if (anchorCount <= MaxAnchorCount && aliasCount <= MaxAliasCount)
        {
            return null;
        }

        return new SuiteValidationError(
            VfxCodeCatalogue.SuiteAliasLimitExceeded,
            null,
            $"The suite declares {anchorCount:N0} YAML anchor(s) and uses {aliasCount:N0} " +
            $"alias reference(s), exceeding the limit of {MaxAnchorCount:N0} anchors / " +
            $"{MaxAliasCount:N0} aliases. This DSL does not use YAML anchors/aliases; a small " +
            "number of them can expand a tiny file into a huge one once re-serialised.",
            null,
            null);
    }

    /// <summary>
    /// Computes the maximum combined nesting depth by consuming YamlDotNet's own low-level
    /// <see cref="Scanner"/> token stream directly — never constructing a <c>Parser</c> or
    /// <c>Deserializer</c> (see this type's remarks for the empirical evidence that the Scanner
    /// alone is safe to run on hostile input where the full pipeline is not).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Counts <see cref="BlockSequenceStart"/>/<see cref="BlockMappingStart"/>/
    /// <see cref="FlowSequenceStart"/>/<see cref="FlowMappingStart"/> tokens against their
    /// matching <see cref="BlockEnd"/>/<see cref="FlowSequenceEnd"/>/<see cref="FlowMappingEnd"/>
    /// tokens. The Scanner emits one start/end token pair per real nesting level for ordinary
    /// indentation, compact block-sequence chaining, <c>?</c> complex mapping keys and flow collections,
    /// so this single counter needs no construct-specific logic of its own. The exceptions are an
    /// indentless sequence and a single-pair flow mapping: neither has a start token, so each such level
    /// goes uncounted (see this type's remarks for what that means in practice).
    /// </para>
    /// <para>
    /// <b>Early exit:</b> returns the moment depth exceeds <see cref="MaxNestingDepth"/>, rather
    /// than consuming the rest of the token stream. This bounds the worst case to scanning at
    /// most <see cref="MaxNestingDepth"/> + 1 start tokens even if the Scanner were ever slow (not
    /// just deep) for some future adversarial shape.
    /// </para>
    /// <para>
    /// <b>If the Scanner itself throws</b> (a <see cref="YamlException"/> for text it cannot even
    /// tokenise), this returns 0 rather than propagating — this guard's only job is bounding depth
    /// before the real parse, and if depth cannot be determined at all there is nothing to report
    /// FROM THIS CHECK. The real <see cref="YamlToJsonConverter.Convert"/> is built on the exact
    /// same underlying tokeniser and will hit the identical failure at the identical point,
    /// reported as a proper <c>yaml-parse</c> error by <c>SuiteValidator</c>'s own catch for
    /// that — it can never see further into the document than this pre-check did, so no depth
    /// this pre-check missed because of the exception can reach it either.
    /// </para>
    /// </remarks>
    private static int ComputeMaxNestingDepth(string yamlText)
    {
        try
        {
            var scanner = new Scanner(new StringReader(yamlText));
            var depth = 0;

            while (scanner.MoveNext())
            {
                switch (scanner.Current)
                {
                    case BlockSequenceStart:
                    case BlockMappingStart:
                    case FlowSequenceStart:
                    case FlowMappingStart:
                        depth++;
                        if (depth > MaxNestingDepth)
                        {
                            return depth;
                        }

                        break;

                    case BlockEnd:
                    case FlowSequenceEnd:
                    case FlowMappingEnd:
                        if (depth > 0)
                        {
                            depth--;
                        }

                        break;
                }
            }

            return depth;
        }
        catch (YamlException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Counts raw YAML anchor (<c>&amp;name</c>) and alias (<c>*name</c>) tokens via a single
    /// linear character scan with no recursion. Quoted scalars (single- or double-quoted) and
    /// <c>#</c> comments are tracked so that <c>&amp;</c>/<c>*</c> characters inside string
    /// content (e.g. a URL query string) or a comment are not mistaken for real anchor/alias
    /// syntax. Deliberately NOT migrated to Scanner tokens alongside <see cref="ComputeMaxNestingDepth"/>:
    /// this hand-rolled scan was never the subject of an adversarial finding across four review
    /// rounds, unlike depth counting — see this type's remarks.
    /// </summary>
    private static (int AnchorCount, int AliasCount) CountAnchorsAndAliases(string text)
    {
        var anchorCount = 0;
        var aliasCount = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var previousChar = '\n'; // Treats the start of the text like the start of a line.

        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];

            switch (c)
            {
                case '\'' when !inDoubleQuote:
                    inSingleQuote = !inSingleQuote;
                    break;

                case '"' when !inSingleQuote && !IsEscaped(text, i):
                    inDoubleQuote = !inDoubleQuote;
                    break;

                case '#' when !inSingleQuote && !inDoubleQuote && IsTokenBoundary(previousChar):
                    while (i < text.Length && text[i] != '\n')
                    {
                        i++;
                    }

                    continue; // Leave the newline itself for the next iteration.

                case '&' or '*' when !inSingleQuote && !inDoubleQuote && IsTokenBoundary(previousChar) &&
                                      i + 1 < text.Length && IsAnchorNameCharacter(text[i + 1]):
                    if (c == '&')
                    {
                        anchorCount++;
                    }
                    else
                    {
                        aliasCount++;
                    }

                    break;
            }

            previousChar = c;
            i++;
        }

        return (anchorCount, aliasCount);
    }

    /// <summary>
    /// A character that could legitimately precede a YAML anchor/alias/comment introducer:
    /// whitespace, a line start, or a punctuation character that begins a new value position.
    /// Used to avoid mistaking, say, the '&amp;' in a URL query string ("...?a=1&amp;b=2") for an
    /// anchor — that '&amp;' is preceded by a digit, not a token boundary.
    /// </summary>
    private static bool IsTokenBoundary(char c) => c is ' ' or '\t' or '\n' or '\r' or '[' or '{' or ',' or ':' or '-';

    private static bool IsAnchorNameCharacter(char c) => char.IsLetterOrDigit(c) || c is '-' or '_';

    /// <summary>
    /// Whether the double-quote character at <paramref name="index"/> is escaped by an odd number
    /// of immediately preceding backslashes (so <c>\"</c> is escaped, but <c>\\"</c> is not — the
    /// backslash itself was escaped, and the quote is a real, unescaped one).
    /// </summary>
    private static bool IsEscaped(string text, int index)
    {
        var backslashes = 0;
        var i = index - 1;
        while (i >= 0 && text[i] == '\\')
        {
            backslashes++;
            i--;
        }

        return backslashes % 2 == 1;
    }
}
