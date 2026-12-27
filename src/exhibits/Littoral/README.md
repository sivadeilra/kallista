# Kallista · Littoral

> *What the sea takes back.*

**Littoral** is the intertidal companion to [*Leeward*](../Leeward/README.md), completing an
elemental Vitrine diptych. Where *Leeward* places human monuments and indifferent dark
basalt polyhedra inside a wind-blown desert box, *Littoral* sets the same sculptures on an
inclined, erodible foreshore inside the same austere `#000000` void and hair-thin
medium-gray wireframe vitrine—and lets ocean wave sets advance up the beach and pull back
out to sea.

---

## 1. Visual & Poetic Grammar

- **The Specimen Shore (`BoxMin = (-1.35, 0.00, -1.05)` to `BoxMax = (1.35, 1.25, 1.05)`).**
  Nothing exists outside the 12 axis-aligned medium-gray wireframe borders except pure
  `#000000` black. Along the `-X` seaward face, open water enters in irregular ocean sets;
  toward `+X`, a gently sloped foreshore beach rises from `y ≈ 0.03 m` to `y ≈ 0.36 m`.
- **Monuments & Indifferent Geometry.** Museum scans (*Julius Caesar* facing `15°` into
  the incoming surf, Rodin's *The Thinker*, Saint Louis's *Striding Eagle*, Berlin's
  *Socrates & Seneca*, Monaco's *Napoléon Ier*) rest partially embedded in the foreshore
  beside procedural dark-basalt Platonic solids.
- **Persistent Witnesses (`Witness`: `All`, `Starfish`, `Chime & Flag`, `None`).**
  Three witnesses inhabit the shore and endure untouched across every tableau washout:
  1. **The Intertidal Starfish (`SeaStar`)** — a five-armed *Asterias* sea star that creeps
     imperceptibly (`~1.8 cm/s`) across the wet swash zone via coordinated tube-foot arm
     reaches, flexing continuously in 3-D to hug the live foreshore sand topography,
     flattening gently when a fast surf bore washes over it, glistening wet as the backwash
     retreats, and continuing its uninterrupted journey across every tableau transition.
  2. **Coastal Sea-Chimes** — five patinated bronze tubes voiced a fifth deeper than
     *Leeward* (`A4–B4–E5–F#5–B5`), swaying in the onshore/offshore sea breeze.
  3. **Backshore Marker Standard** — an XPBD cloth coastal pennant / maritime *vexillum*
     planted on the upper berm where only the highest swash tongues reach its staff.

---

## 2. Coupled GPU Hydro-Morphodynamics (`256 × 200`, `1.05 cm` cells, 10 substeps/frame)

1. **Positivity-Preserving Nonlinear Shallow-Water & Bore Solver (`WaterStepCS`).**
   Integrates depth and momentum `(h, hu, hv)` with Audusse hydrostatic reconstruction
   across moving wet/dry shorelines down to `0.2 mm` swash sheets, Chezy/Manning bed
   friction, immersed 3-D solid obstacle reflection (`SolidFootprintCS`), and Froude-slope
   breaking-roller dissipation (`rollerEnergy`) so incoming swells shoal up the beach,
   steepen into asymmetric whitewater bores, run far up the dry slope, pause, and accelerate
   seaward as gravity backwash that collides with the next incoming wave.
2. **Wave Groups & Tidal Regimes (`SwellDirector`).**
   - *Swash Set* — 4–6 grouped waves with envelope modulation and slight directional spread
     (`±14°`) producing longshore refraction and V-shaped bow wakes around plinths.
   - *Neap Calm* — glassy, ankle-deep lapping swells where mirror-wet sand reflects the
     sculptures and stranded foam lace slowly pops and fades.
   - *Cross Swell* — two intersecting wave trains (`+15°` and `-13°`) whose constructive
     crests throw diagonal swash tongues high up the beach.
   - *Undertow Drawdown* — a deep seaward trough exposes carved horseshoe scour moats
     before a steep plunging bore charges ashore.
3. **Erodible Foreshore, Scour Moats, Foam Lace & Capillary Wetness (`BedAndSurfCS`).**
   - Vortex acceleration around sculpture bases and basalt corners scours horseshoe moats
     and dendritic backwash rills while submerged/subaerial repose slumping smooths steep
     scarps, conserving per-cell RGB sand color (`BedTex.yzw`).
   - `SurfAuxTex` advects cellular seafoam (`.x`), tracks capillary sand moisture (`.y`,
     darkening wet sand via Lekner–Dorfman internal reflection and adding thin-film mirror
     reflections of the sky and sculptures before slowly drying over `~14 s`), and records
     recent wave run-up height (`.z`) so wet stone rims glisten dark up the flanks of
     Caesar and the basalt polyhedra between big sets.
4. **Sea-Spray & Splash Particles (`SprayStepCS`, `65,536` particles).**
   Breaking wave rollers and wave-on-stone impacts launch ballistic white spindrift arcs
   carried shoreward by the sea breeze and shadowed by the `1024 × 1024` shadow map.
5. **King-Tide Washout (`TableauPhase`).**
   At the end of a tableau (*Tableau Cycle*, *Brisk Cycle*, or *King-Tide Now*), sea level
   rises and powerful storm bores surge all the way up the foreshore, slumping the soaked
   sculptures and basalt polyhedra from their undermined bases and saturated crests into
   wet sand bars of their **exact solid RGB color** (`marbleCol`, `basaltCol`, `travCol`)
   that the retreating ebb pulls completely out to sea—while the starfish keeps creeping
   uninterrupted into the `500 ms` fade-in of the next tableau.
