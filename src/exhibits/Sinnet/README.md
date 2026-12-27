# Sinnet — order that holds itself up

*A short note on why this exhibit exists, written while building it. The curator gave one
word — **macramé** — and left the rest open.*

## The argument

Every other piece in this gallery is a **field**. Sand, particles, oscillators, cells: many
small things, and order emerging from them *statistically*. Repose states the consequence
outright — the bell is imposed by the space the sand happens to be falling through, and it is
always temporary.

A knot is the opposite of all of that.

It is **discrete** — tied or not, with no probability in it. It is **exact**. And it is
**load-bearing**: a macramé panel hangs on a wall because its own topology and friction are
strong enough to carry it. Nothing glues it. The pattern is the structure.

So where the rest of the collection finds order in *numbers*, Sinnet finds it in **topology**.
It is the counterweight to Repose in the same way Quincunx is: the same subject approached from
the opposite side.

## The mathematics

Macramé is braid theory that people do with their hands. Every pattern is a word in a braid
group: each knot is a generator that decides which cord passes in front of which, and how the
cords are permuted between slots. Three facts from the craft carry the whole piece:

- A **square knot** is two half knots of *opposite* handedness. The twists cancel, so it lies
  flat and returns each working cord to the side it came from.
- A **spiral sinnet** is the same half knot repeated with the *same* handedness. Nothing
  cancels, rotation accumulates, and the working pair winds around the core as a double helix.
  Cancellation versus accumulation, made of string.
- A **diamond** is a diagonal hitch band and its mirror — a permutation followed by its
  inverse, which is why the cords come home.

The generator (`SinnetPattern`) is written to honour this: it holds a slot→cord map and each
knot *permutes* it. The spiral is generated as one continuous helix rather than as repeated
knots, because that is what accumulated rotation physically is.

## The alphabet

| Motif | What it is |
|---|---|
| **Net** | alternating square knots — the classic open diamond lattice |
| **Spiral** | half-knot sinnets — columns of winding double helix |
| **Chevron** | diagonal double half hitches — a rib that is a visible permutation |
| **Diamond** | a chevron and its inverse, enclosing a single square knot |
| **Bar** | two dense square-knot rows — a divider |

A director composes bands against a height budget, never repeating a motif twice running, and
always leaving room to hang a fringe (cut straight, V, inverted V, or arc).

## The making and the drape

The panel is **tied from the top down** — the working line descends and the piece comes into
being row by row, because in a craft the making is worth watching. Then it hangs.

The drape is split the way the real object is: the knotted body is **stiff** (the knots lock it,
so it swings from the bar as one piece, and a push sets it swinging), while below the last knot
the cords are **cut loose** and run on Verlet with gravity and a slow breeze. Rigid where the
pattern holds, free where it stops.

Cords are drawn as round shaded cord — cylindrical normals, a specular sheen, visible fibre
twist — and painted **back to front**, so every crossing resolves its own over-and-under and
each cord drops a soft contact shadow on whatever lies behind it.

Palettes: *Linen*, *Jute*, *Indigo* (dyed pairs), *Rose* (dyed edges).

---

## Second pass: material, and the cord path as an object

The first cut drew each segment as its own quad with flat ends, so at a sharp angle the cords
read as sticks cut and laid over each other. Cords are now **capsules**: the pixel shader takes
the distance to the line segment, which gives hemispherical ends and, more importantly, a
correct surface normal right through a join. Two follow-on subtleties were needed to stop a
cord reading as a string of beads:

- A segment's contact shadow and fuzz are cast **only alongside it**, never past its caps —
  otherwise every node prints a tick on its own neighbour.
- A segment keeps its start hemisphere but **drops its end cap**, so consecutive segments tile
  exactly instead of double-covering, and the next segment's hemisphere forms the round join.
  A cord's last segment ends flat, which is what a cut end looks like anyway.
- The fibre pattern is measured along the cord's **rest** length, so it stays continuous where
  the fringe stretches under tension.

### Materials

Cord is not one substance, so `Material` models the surface rather than the colour:

| Material | Character |
|---|---|
| **Jute** | dense, wiry, hard-spun three-ply, coarse grain, sparse long **stray fibres** |
| **Yarn** | soft and light, barely spun, a dense short **halo** of fibre, almost no specular |
| **Cotton** | three-ply rope, mild nap, a gentle sheen |
| **Silk** | smooth and hard-edged, a bright band running the length of the cord |

Fuzz is one model with two readings: sparse and long is a stray strand, dense and short is a
halo. Fibres forward-scatter, so fuzz is lit *brighter* than the cord it stands off from.

### The path as a mathematical object

Since the grammar knows the braid word, it knows exactly how much rotation each cord has
accumulated at every point — so each node carries a **twist** value in turns. Square knots put
a bump in it that cancels to zero; spiral sinnets add half a turn per knot and never give it
back.

The `Reading` option shows the same panel three ways:

- **Material** — the cord as a physical object.
- **Twist** — coloured by accumulated rotation: cool where it cancels, hot where it piles up.
  Cords that pass through a spiral carry their twist *downward through every later band and into
  the fringe*, while cords that never entered one stay cool. The braid word, read back off the
  object — and a memory the cord holds because of its topology, not because anything painted it.
- **Cord** — each cord its own hue, so a single strand can be followed through the permutations.

---

## Third pass: density, and the use of empty space

A sampler of knots is not a composition. What was missing was **negative space used
deliberately** — long quiet runs of bare cord, then a cluster of knots that gathers everything.

`Density` (0 open … 1 dense) drives three things at once:

- **Region.** A band no longer has to span the full width. Open work ties one or two groups and
  leaves the rest as straight cord; dense work runs edge to edge.
- **Clustering.** The director holds the same region across consecutive bands about half the
  time, which piles knots into one area and leaves the neighbouring cord quiet — so density
  varies *across* the panel, not just down it.
- **Interval.** The straight run between bands scales from a breath to a long silence.

And a new motif for the phrase that prompted all this — *a small number of knots that pull the
composition together*: the **Gather**. A run of cords is drawn into a tight bundle, bound with a
wrapped coil of one of its own cords, and let out again below. At full width it cinches the
whole piece to a waist; over four cords it is a small knot holding one quiet corner.

Two things the open compositions exposed, both invisible while everything was dense: the lark's
head was peaking *above* the bar (a picket fence) rather than folding around it, and the ply
twist was phase-aligned across every cord, so the bands lined up into rows and read as dashes.
Each cord now carries its own twist phase, and the across-cord term is kept under one full turn
so it resolves as a groove instead of aliasing.

---

## Fourth pass: the scene

Density gave the panel light and shade, but a single dense cluster in a quiet field is still a
**still life**. The curator pointed at film: a scene usually has a dominant subject *and* a
secondary one, and the two are in dialogue. Supplicant and king. Two lovers. Quest-giver and
adventurer. Warrior and protected. Mother and child.

The archetypes are not decoration — they are a precise vocabulary for **how the asymmetry
works**, and each translates into spatial grammar a hanging panel can actually speak:

| Scene | The grammar |
|---|---|
| **King** | dominant high, wide, formal; secondary small, low, off to one side — the distance itself is the deference |
| **Lovers** | two near-equal masses at the same height, mirrored, a charged gap between, joined below |
| **Quest** | above and below, overlapping — and something passes down between them |
| **Warrior** | one spans *wider* than the other and sits beneath it, bearing the weight |
| **Mother** | not adjacent but **enclosing** — the small one held inside the large one |

To say any of this the bands had to stop working on a single range and take a **slot mask**, so
two subjects can exist side by side at the same height.

The one that justifies the whole idea is **Quest**, where the gift is literal: the giver's mass
contains a spiral, and cords that pass through it carry accumulated twist down into the
adventurer's cluster. In the *Twist* reading you watch the inheritance descend. The archetype
isn't illustrated — it is structural.



