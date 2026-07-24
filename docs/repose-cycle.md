# Repose — The Endless Fall

*A planning document for the evolution of **Repose** from a single granular Galton board
into an infinite vertical journey: one conserved body of sand falling forever through a
sequence of transforming spaces, each imposing its own kind of order, a "director"
choosing what comes next.*

## The idea

The sand never changes. It is conserved, neutral, indifferent — the same six thousand
grains from the first chamber to the last. Everything we read into it — a bell curve, an
hourglass's patience, a dune in the lee of a stone, a red or a blue identity — is
**imposed by the space it happens to be falling through, and it is always temporary.**
The next chamber undoes it.

It is a granular river of Heraclitus: the same sand, never the same shape. That is the
spine that holds the piece together, and it is why the name still fits — the sand comes
to *repose* in each chamber, and is *re-posed* by the next.

## The core mechanic: one fall, not a slideshow

Rather than discrete scenes that clear and reset, the world is a single **infinite
vertical shaft**. Chambers are stacked in world coordinates, one below the next. The same
grains fall under a global gravity, draining out the bottom of one chamber and into the
top of the one below. The **camera follows the sand down**; spent chambers scroll up off
the top and are retired, fresh chambers are generated below.

This buys three things:

- **Continuity.** Nothing teleports or resets. Gravity carries the *same* grains through
  every transformation. The transition the curator pictured — "the pins and the sand rise
  up, revealing the next scene" — is simply the camera descending.
- **Trivial force dispatch.** Each grain feels the forces of whichever chamber's vertical
  band it currently occupies. A grain straddling a boundary feels both as it crosses, so
  transitions require no special-casing.
- **The drain *is* the transition.** The floor of a chamber opens into an aperture; the
  ordered arrangement (a bell, a dune) *pours back into a stream* and falls into the next
  chamber. Watching structure dissolve back into flow is itself part of the beauty.

### Camera rhythm

A breathing beat, not a constant drift: the camera **holds** while a chamber's emergent
behaviour resolves (the bell forms, the dune builds), then **descends** as the sand drains
into the chamber below. Settle → hold → release → fall → settle. Repose and motion,
alternating.

## Grain memory

The coloring/bleacher idea is the deepest part: it gives the sand **state that persists
across spaces**. Each grain carries a small attribute vector — at minimum a colour tag,
later perhaps size, "charge", or "temperature". Chambers *read and write* it:

- A **Coloring** chamber writes colour once, on entry (left zone → blue, right → red).
- Downstream chambers *render* that colour, so a later Pins chamber visibly shows how the
  two populations mix into the bell. The colour becomes a **tracer** that makes
  segregation and mixing legible.
- A **Bleacher** resets it to base sand.

The sand thus has memory, and forgetting. This is the mechanic that makes the emergent
behaviour "suggest meaning".

## The chamber vocabulary

Each chamber reveals a different law. The first four are the starter set; the rest enrich
the director's palette.

| Chamber | The law it reveals |
|---|---|
| **Pins** (built) | Central Limit Theorem — statistics from independent chance |
| **Hourglass** | Beverloo flow — constant discharge, independent of how much remains (time itself) |
| **Wind / Drifts** | Aeolian deposition — dunes form in the wind-shadow of obstacles, then collapse when the obstacles fade |
| **Coloring → Bleacher** | Identity and memory — tracing, mixing, erasure |
| *Sieve* | Size segregation (pairs with grains coloured by size) |
| *Vortex drain* | A spiral sink — sand winds into a central well |
| *Repose plateau* | Angle-of-repose avalanches — self-organized criticality (a nod to Mandala) |
| *Chladni floor* | A vibrating base drives grains onto nodal lines — pattern from resonance (a nod to Chorus) |
| *Glyph pins* | Pins arranged as a letterform — the sand momentarily *spells something* before draining |

## The director

A small **weighted state machine**, not an authored script. It tracks state (are the
grains coloured? what was the last chamber?) and generates the next chamber below by rules
that keep the sequence alive:

- Never repeat a chamber immediately.
- **Coloring must eventually be followed by a Bleacher** — set up, then pay off.
- Weight toward contrast: a chaotic Wind chamber reads best after a serene Hourglass.

The result is endless, non-repeating structure without a fixed sequence — a poem that
composes its own stanzas.

## Architecture

- **World space.** Grain `py` becomes an unbounded world coordinate (increasing downward
  as the sand falls, or the shaft descends). A camera offset maps world → clip;
  everything renders relative to the camera. Because the sand is a finite packet, only a
  band of ~1.5–2 chamber-heights is ever active at once, so the spatial-hash grid tracks
  that band rather than a fixed `[-1,1]` box.
- **`IChamber`.** Each chamber owns a vertical band `[top, bottom]` and provides: its SDF
  geometry (obstacles/walls/pins), its extra force rules (wind, coloring writes), its
  drain aperture, its rendering, and a `Done` signal (the sand has drained through). The
  existing pins+slots logic becomes the first `IChamber`.
- **Force dispatch.** Global gravity + drag for every grain; then each grain is routed to
  its chamber by `py` band and feels that chamber's local forces. Grain–grain contacts
  stay global (they don't care about chambers).
- **Per-grain colour.** Extend the grain GPU buffer to carry a packed colour so the
  render can tint each disc; chambers write it, the Bleacher clears it.

## Build phases

1. **Foundation (the spine).** Refactor to world-space + camera-follow + an `IChamber`
   interface + a drain aperture, running *just the existing Pins chamber on a loop*
   (pins → drain → descend → fresh pins). Proves grain-persistence and continuous descent
   at 60 fps. This is the riskiest, most reusable part, so it goes first.
2. **Hourglass.** The purest, simplest new chamber (two SDF funnels + a neck). The
   director now alternates two spaces; proves the multi-chamber system and Beverloo flow.
3. **Coloring + Bleacher.** Adds per-grain colour state and tracer rendering — the memory
   mechanic.
4. **Wind / Drifts.** A wind force field + fading obstacles. The most dynamic chamber, so
   it comes once the spine is solid.
5. **Director grammar + more chambers + transition polish.** Rest-beat tuning, contrast
   weighting, and a few more chambers from the vocabulary.

The single-board Repose (commit `b29d42e`) remains the guaranteed-good fallback at every
step; the cycle is grown on top of it, never at its expense.

---

## Built (2026-07)

All five phases are implemented and pushed. The endless fall runs with seven chamber
types, a weighted-random director, per-grain colour memory, and camera-follow descent.

**Chamber vocabulary realised** (dispatched by world position; each grain feels its
chamber's forces):

| Type | Chamber | Behaviour |
|---|---|---|
| 0 | **Pins** | emergent bell (CLT) in collection slots |
| 1 | **Hourglass** | shelf-with-hole meters sand into the lower bulb (stable; no steep-funnel fling) |
| 2 | **Coloring** | splitter disc + paint zones → blue-left / red-right |
| 3 | **Bleacher** | wash line resets colour to sand |
| 4 | **Wind** | steady breeze + fading posts → drifts that collapse at drain |
| 5 | **Vortex** | swirl + inward pull → whirlpool into a central sink |
| 6 | **Avalanche** | central mesa; sand piles and cascades off the edges at repose |

**Mechanics.** Chambers tile with period 2 in world y; camera baked into the grain upload
and tiled in the background shader; a hopper **funnel** drain (V floor + central aperture)
guides all sand out; the world **rebases** +2 once >95 % has handed off (invisible via
period-2 tiling + camera shift). Per-grain colour is packed into the grain buffer's `w`
lane and persists across chambers until bleached. Continuously-agitated chambers (Wind,
Vortex) drain on a timer; settling chambers hold ~2.4 s so the pattern can be admired.

**Stability lessons** (in repo memory): inelastic sand (`Cn` high, e≈0.25), a
terminal-velocity clamp, and flat/gentle collision surfaces (never steep static funnels
holding a full column) keep the DEM stable.

**Director.** A weighted grammar: mostly plain chambers, ~25 % chance to set up colour,
always paid off with a bleach within a few chambers, no immediate repeats.

Commits: Phase 1 `339f10d`, Phase 2 `c9adc27`, Phase 3 `d68adb5`, Phase 4 `d5eb1ef`,
Phase 5 `77c183b` / `6984cd8` / `6e52a38`.

