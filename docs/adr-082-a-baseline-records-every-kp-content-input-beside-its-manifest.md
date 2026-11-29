# ADR-082: a test-baseline records every K_P content input beside its manifest

**Status:** accepted (2026-11-29). Extends the box baseline (AUTOMATION-1793) and
`TestBaseline.KnownInputs`.

## Context

A box baseline vouches for a project at restart only while the T to T' diff sees every input
the project's K_P content labels digest (`BoxBaseline.judgeProject`, `covers`). The diff
compares T's manifest with the working tree, so an input must be a manifest path, or a "known
input" T recorded with its digest. Known inputs held one path, `.config/dotnet-tools.json`
(`TestEvidenceKey.EvidenceKnownInputs`).

A project's K_P also digests inputs the manifest never holds: declared reads such as
CHANGELOG.md, launchd plists, fixtures. On the intelligence land host, over the week to
2026-11-29, about 50 box-baseline adoptions each refused 4-7 projects with "its K_P covers
inputs outside the baseline manifest". Every refused project ran in full.

## Decision

When a full pass files T's baseline, every K_P content input of each configured project at T
(`BoxBaseline.contentInputs` over `TestEvidenceRun.inputsOf`) that the manifest does not hold
is recorded as a known input, with its digest at T (`TestBaseline.knownInputsAt`). The restart
check is unchanged: such an input is accepted only while its digest is still T's, and a moved
one still refuses its project.

## Cost

Filing a baseline now hashes the configured projects' K_P inputs once more. It happens only for
a full pass that earns a baseline, never on an impact-filtered run.
