# PILOT.md

What a plane can and cannot do in this repo. The node quotes this page whole into the planner, worker and reviewer
briefs, so it stays short. `CLAUDE.md` holds the architecture, each codec's provenance and its validation; this page
holds only what a flight needs to plan, build, check and land.

## Flight code

This repo's flights are coded `COD` and the issue number: the flight on issue 127 is `COD127`, on branch `flight/cod127`.
A further flight on the same issue takes a letter, a to e (`COD127a`).

## What a plane can and cannot do

- A plane is a git worktree at `<repo>/.claude/worktrees/<code>` on `flight/<code>`. Work and commit only there. Do not
  push, open a PR or merge; the controller lands the flight. Leave nothing uncommitted, and put scratch output
  outside the plane.
- Codecs has no sibling dependencies, so a plane builds everything it needs. Its consumers (`Fonts.Lib`, `DIR.Lib`,
  `Console.Lib`, `SdlVulkan.Renderer`, `WebGl.Renderer`, `FC.SDK`, `tianwen`, `pilot`) cannot be built from a plane: a
  change's effect on one is named in the leg's report, not checked. A change a consumer must make is its own flight in that repo:
  `pilot follow-up <owner/name> --title ...`, never `gh issue create`.
- **Provenance is per codec; read that codec's section of `CLAUDE.md` first.** Where it says clean-room or spec-derived,
  the reference program (libwebp, ffmpeg, x265, OpenJPEG, jbig2dec and the like) is run as an oracle and its source is
  never read or transcribed. JXR is the opposite: a table-exact port of the jxrlib source, matched byte for byte.
- **A skipped oracle is not a passing one.** The external oracles (`jxrlib`, `jpegenc`, OpenJPEG, `dwebp`, `jbig2dec`,
  `ffmpeg`, a browser) are git-ignored or installed, so in a fresh plane their tests skip. Read the skip count, and name
  in the report each oracle the change needed and did not have. CI sets `REQUIRE_ORACLES=1` and fails without them.
- Never run a mutation list (`tests/mutation/lists/*.py`): every entry is a build and a test run. It is the `Mutation
  check` workflow's, started from the Actions tab or the `mutation` label. `--only <part of a name>` for one or two is fine.
- BenchmarkDotNet finds the project copies in other planes and stops: pass `--inProcess`. A timing taken while other
  jobs run is not a result; say what else ran.
- Never wait with a job that sleeps or polls: use `pilot leg wait --for-file <path>` and end the turn. Long builds
  and test runs go through `pilot run -- <command>`. The machine is shared, so a job may wait its turn first.

## Build and check

Always `-c Release`, as CI does. Run from the repo root.

```bash
dotnet build Codecs.JustTests.sln -c Release
dotnet test tests/SharpAstro.Codecs.Tests -c Release --no-build --filter "FullyQualifiedName~Bmp"
```

- The solution is `Codecs.JustTests.sln`. `Codecs.sln` holds only the libraries, so a test run on it runs nothing.
- Tests are xunit.v3 with Shouldly on the VSTest runner, so narrow with `--filter "FullyQualifiedName~..."`. The whole
  suite is CI's; a leg runs the codec it changed.
- Compare a decoded image's samples with `ShouldEqualSamples`, never Shouldly's `ShouldBe` on the whole array.
- A golden or fixture that no longer matches is investigated, never regenerated as the first answer. A leg that changes
  output on purpose regenerates only the ones it means to (`REGEN_*` variables, `make-fixtures.sh`) and names each.
- The pinned oracle versions (commit ids and SHA-256 sums in the `Oracle/` scripts) are part of the byte-exact claims:
  moving one is its own leg.
- AOT compatibility is required (`IsAotCompatible`): no reflection. Input is untrusted: a size read from a file is
  bounded before anything is allocated from it.

## Compatibility and release

- **Merging to `master` publishes** every package of the family to nuget.org at one shared version. There is no preview
  package here, so a consumer waits for the release.
- Consumers compile against the published packages, so a binary break is a real break even when every caller still
  compiles. A break is a major, and every consumer then moves all its SharpAstro codec packages together.
- A flight that adds API bumps `VersionMajorMinor` in the root `Directory.Build.props` (additive is a minor, a break is
  a major) and adds its `## Major.Minor` section to `CHANGELOG.md` in the same commit. Nothing derived from that number
  is hand-edited. Package versions live in `Directory.Packages.props`, never in a `.csproj`.
- A change to what a codec reads or writes updates its row in `CODECS.md`.

## How a flight merges

- master has no merge queue, but its ruleset requires **linear history** and refuses force pushes, so a PR lands by
  squash or rebase, never as a merge commit. Take master by a merge (`git fetch origin`, `git merge origin/master`),
  never a rebase, and never push with `--force`. A merge that resolved a conflict cannot be rebased onto master; say so
  in the leg's report, so the PR lands squashed.
- Keep a flight's commits few and each one whole.

## Writing

No em-dashes, and no `--` in their place: a full stop, a comma, a semicolon or parentheses. This holds for prose,
comments and commit messages. Keep existing comments unless they are outdated or wrong.
