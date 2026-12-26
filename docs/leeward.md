# Leeward — what the wind puts down

*A design document for **Leeward**: an artificial wind-tunnel vitrine in black space,
where Platonic solids and museum sculptures share a floor while a 3-D fluid and blown
sand negotiate their burial.*

## The argument

Elsewhere in the gallery, **Erosion** remembers by *subtraction*: water cuts rock away
and leaves its vanished courses as canyons. **Repose** remembers *momentarily*: six
thousand grains take the shape of a chamber and immediately drain out of it.

**Leeward** remembers by *addition and shelter*.

A bounding box floats in pitch-black space, marked only by twelve hair-thin medium-gray
lines along its axes. Nothing pretends this is a desert. It is an instrument — a
vitrine, a laboratory frame. Inside it, each run composes a small still life on the
invisible floor: one or two pure mathematical solids (a tetrahedron, an octahedron, an
icosahedron — all plane and edge, zero history) beside one or two scanned human
sculptures (a marble bust of Caesar, a perched eagle, a seated figure — all brow,
drapery, feather, and chisel mark).

Then the air begins to move, and sand enters on the wind.

The wind does not know the difference between Euclid and Rome. It knows only **pressure
gradients, boundary-layer separation, stagnation zones, and leeward wakes**:

- Against a **Platonic solid**, separation happens along straight edges; sand banks into
  clean geometric wind-ramps upwind and long, knife-ridged drift tails in the lee.
- Against a **sculpture**, wind accelerates over exposed crowns, noses, and shoulders —
  scouring them bare — and stalls inside eye sockets, collarbones, folded knees, and
  carved recesses. Sand settles there first, softening expression before building outward
  into drifts.

Given enough time, the octahedron and the emperor converge toward the same ~34° slope.
The piece lives in the long middle before they get there, when geometry, anatomy, and
aeolian physics are all legible at once.

---

## The physics

Three coupled processes run on the GPU, linked through a shared 3-D volume:

### 1. Wind — 3-D immersed-boundary fluid with vorticity confinement

Air velocity $\mathbf{u}(\mathbf{x}, t)$ and pressure $p(\mathbf{x}, t)$ evolve on a 3-D
Eulerian grid (`RWTexture3D`) under incompressible Navier–Stokes with an immersed solid
mask $\chi(\mathbf{x}, t) \in [0, 1]$:

$$\frac{\partial \mathbf{u}}{\partial t} + (\mathbf{u} \cdot \nabla)\mathbf{u}
  = -\nabla p + \nu \nabla^2 \mathbf{u} + \epsilon (\mathbf{N} \times \boldsymbol{\omega})$$

$$\nabla \cdot \mathbf{u} = 0$$

- **Variable inflow.** The upwind face injects a breathing wind: a prevailing axis modulated
  by slow directional wander, gust envelopes, and large-eddy curl perturbations. Lulls let
  suspended clouds drop; gusts scour exposed crests.
- **Vorticity confinement.** On any practical real-time grid ($128 \times 80 \times 128$),
  numerical diffusion damps the exact small-scale structures that govern sand deposition.
  Restoring $\epsilon (\mathbf{N} \times \boldsymbol{\omega})$, with
  $\boldsymbol{\omega} = \nabla \times \mathbf{u}$ and
  $\mathbf{N} = \nabla |\boldsymbol{\omega}| / |\nabla |\boldsymbol{\omega}||$, keeps
  wake eddies, lee recirculation bubbles, and upwind **horseshoe vortices** alive.
- **Two-way solid coupling.** The solid mask $\chi$ is the union of the static 3-D models
  and the accumulated sand volume. As a drift grows in the lee of a bust or upwind of a
  cube, the wind must climb over the sand it just deposited — shifting the stagnation
  zone and growing genuine windward ramps and leeward slip-faces.
- **Contour lines.** Rather than fogging the vitrine with smoke, a sparse set of ribbon
  streamlines is integrated through $\mathbf{u}$. Faint, fine strokes stretch and brighten
  where flow accelerates over a shoulder or edge, and curl lazily into the leeward wake.

### 2. Airborne sand — suspension and saltation

Following Bagnold (*The Physics of Blown Sand and Desert Dunes*, 1941), blown sand lives
in structured GPU buffers (~500k–1M grains) and moves under gravity and quadratic
aerodynamic drag relative to the local wind:

$$\frac{d\mathbf{v}}{dt} = \mathbf{g}
  + \frac{1}{\tau_p}\bigl(1 + \beta |\mathbf{u}(\mathbf{x}) - \mathbf{v}|\bigr)
    \bigl(\mathbf{u}(\mathbf{x}) - \mathbf{v}\bigr)$$

- **Saltation.** Grains striking hard stone or packed sand above impact speed rebound
  inelasticly with a small normal-scattered splash, hopping across the floor and ricocheting
  off facets.
- **Deposition.** When a grain enters a low-velocity shelter (lee wake, concave recess,
  upward-facing ledge) and its impact speed and local wind shear fall below the fluid
  threshold, it condenses out of the particle buffer and adds mass to the resting sand.
- **Erosion / re-entrainment.** When a gust drives tangential wind shear across exposed
  resting sand above threshold, surface sand is plucked back into the airborne stream.
- **Boundary rules.** The floor of the bounding volume is solid (so horseshoe scour moats
  and leeward dune tails form around the base of each piece); the downwind and side exits
  are open, letting uncaptured sand blow cleanly out into the black void.

### 3. Resting sand — volumetric drifts, micro-crevice dusting, and avalanches

A single 2.5-D heightmap cannot hold sand simultaneously on a statue's head, in its lap,
under an arch, and on the floor beneath. Resting sand therefore uses a **dual
representation**:

1. **3-D volumetric sand field (`RWTexture3D<float>`).** Stores sand occupancy per voxel
   across the full 3-D box, supporting arbitrary overhangs, caves, and multi-tiered
   surfaces.
2. **Surface dust accumulation.** High-resolution meshes catch thin initial dust in
   upward-facing micro-relief (eyelids, hair locks, chisel grooves) before a full voxel
   of drift depth accumulates, so fine sculptural features register the very first
   fall of sand.

**Angle of repose and hysteretic avalanches.** Dry sand does not ooze continuously; it
holds up to a static failure angle $\theta_s \approx 36^\circ$ and, once triggered,
relaxes down to a dynamic angle $\theta_d \approx 32^\circ$. In our 3-D cellular/continuum
relaxation pass:

- Unsupported sand ($\text{below} < 1$ and not resting on solid $\chi_0$) falls under
  gravity.
- Supported sand compares local pile height across its horizontal neighbourhood against
  $\tan \theta_s$ (or $\tan \theta_d$ where a cell is already marked *sliding*). Excess
  mass cascades outward and downward around solid obstacles, propagating discrete
  **avalanches** down facets and limbs until slopes settle back to repose.

---

## Visual language and staging

- **The vitrine.** Pure `#000000` void. Twelve crisp, anti-aliased 1-px lines in muted
  neutral gray mark the axis-aligned bounding volume. Nothing outside the box exists.
- **The inhabitants.** Each composition places 3–4 objects on the floor with collision-free
  spacing:
  - *Platonic solids* (tetrahedron, cube, octahedron, dodecahedron, icosahedron) — crisp
    flat normals, cool dark basalt or matte alabaster.
  - *Sculptures* (free CC0 / public-domain museum scans: classical Roman portrait busts,
    perched marble eagle, seated contemplative figures, carved reliefs) — rendered at full
    triangle-mesh fidelity so stone grain and anatomy stay razor-sharp right up to the
    advancing edge of the sand.
- **The sand.** Smoothed from the 3-D occupancy field into a continuous signed-distance
  isosurface and depth-composited seamlessly against the hardware depth buffer of the
  meshes, shaded with Oren–Nayar diffuse roughness, subtle horizon shadows, and tiny
  directional silica glints.
- **Camera and interaction.** Calm long-lens perspective (turntable orbit + zoom via
  `IPointerSketch`), plus controls for wind strength, gustiness, sand feed rate, contour
  visibility, palette (*Silica*, *Ochre*, *Basalt*, *Ash*), and re-seeding a new
  arrangement of forms.

---

## Build phases

1. **The Vitrine and the Forms.** Create `Kallista.Exhibits.GpuLeeward`, bundle cleaned
   watertight CC0 museum scans alongside procedural Platonic solids, build the 3-D camera,
   wireframe bounding box, stone/marble mesh rasterizer, GPU 3-D solid SDF/voxelizer, and
   `--capture` harness.
2. **The Wind.** Implement the 3-D Navier–Stokes compute solver (`Texture3D`) with
   immersed solid boundaries, breathing gust inflow, vorticity confinement, and sparse
   advected wind contour ribbons.
3. **The Sand.** Add the airborne saltation particle system, deposition/entrainment
   coupling, 3-D volumetric sand + hysteretic repose avalanches, mesh micro-dusting,
   fluid obstacle feedback, and depth-composited SDF sand rendering.
4. **Curatorial Polish.** Tune wind regimes, avalanche crispness, palettes, camera framing,
   and run multi-seed capture sweeps across time to verify genuine wind shadows, scour
   moats, and repose slopes.

---

## Built (2026-12)

Implemented in `Kallista.Exhibits.GpuLeeward` across four modules (`GpuLeewardSketch`,
`LeewardScene`, `LeewardShaders`, and the offline QEM/BVH/SDF compiler `AssetBaker` +
`PlatonicSolids`).

### Sculpture & Geometry Library

Five procedural Platonic solids (tetrahedron, cube, octahedron, dodecahedron, icosahedron,
each resting flat on a face with exact convex-polyhedron signed distance fields) share the
vitrine with five restriction-free / CC0 museum scans compiled into compact `.kmesh`
binaries (~980 KB each: 48k QEM-simplified triangles, discrete concavity, 40-ray BVH
ambient occlusion, and a `64³` `R16_FLOAT` local SDF):

- **Julius Caesar** — Statens Museum for Kunst, Copenhagen (Public Domain Mark 1.0)
- **The Thinker** — after Auguste Rodin (`ritsukasu/The-Thinker`, MIT / public domain work)
- **Striding Eagle** — 16th-century marble, Saint Louis Art Museum (*Three D Scans*)
- **Double Herm of Socrates & Seneca** — Antikensammlung Berlin (*Three D Scans*)
- **Napoléon Ier** — François Joseph Bosio, Monaco (*Three D Scans*)

### Realized GPU Pipeline (`160 × 80 × 128` isotropic cubic voxels, $h = 1/64$)

- **Scene SDF bake (`BakeSolidSdfCS`).** Transforms world voxels into up to six placed
  instances' `64³` local SDFs with exact exterior AABB metric extension in `< 0.2 ms` on
  re-seed.
- **3-D wind (`FluidAdvectVortCS` → `FluidDivCS` → 14× `FluidJacobiCS` → `FluidProjectCS`)
  and external weather (`WeatherDirector`).** Rather than a uniform wind-tunnel feed, an
  external atmospheric director transitions non-repeatingly across four regimes:
  - *Sand Squall* — angled crosswinds (`±32°`) with localized 3-D gust-jet tubes and
    billowing aeolian sand streamers (`SandPlume0/1`).
  - *Laminar Calm* — wind slows and curl/turbulence drops near zero so contour ribbons
    straighten into parallel laminar sheets while lingering silt settles quietly.
  - *Dry Scouring Gale* — external sand supply drops to zero while high-speed oblique
    blasts pluck resting grains off exposed rooftops and dune crests (`ErodeGridRW`),
    scattering and rearranging existing drifts into new leeward wakes.
  - *Shear Front* — asymmetric half-box velocity jets beside calm pockets, driving large
    horizontal shear eddies and intermittent sand puffs.
- **Two-phase aeolian sand (`GrainStepCS` + `SandSlumpFluxCS` + `SandApplyFluxCS` +
  `SandColumnPackCS`).** `131,072` airborne grains (`20,480` bijectively mapped to columns
  for mass-conserving surface scouring via `ErodeGridRW` + `110,592` external plume grains)
  move under quadratic Bagnold drag and gravity, using absolute physical shear speed to
  saltate across exposed floor, scour off windward crests during gales, and settle in
  leeward wakes and upward stone ledges ($n_y > 0.75$). Resting sand cascades via
  hysteretic 8-neighbor avalanches ($\theta_s = 36.5^\circ \to \theta_d = 31^\circ$).
- **Kinetic witnesses & modal soundscape (`WindChime`, `WindBanner`, `LeewardAudio`,
  `SampleWindProbesCS`).** A non-stalling double-buffered GPU probe pass reads 16 live 3-D
  fluid velocities (`DoNotWait` staging) to drive two compliant physical witnesses:
  - *Wind-Chime* — five patinated bronze tubes ($L_k \propto 1/\sqrt{f_k}$, tuned to open
    suspended `D5–E5–A5–B5–E6`) hung around a double-pendulum walnut striker and hammered
    bronze wind-sail (*tanzaku*). Clapper-to-tube collisions transfer momentum to kick the
    struck tube outward and excite real-time 48 kHz Euler–Bernoulli modal synthesis
    ($1 : 2.756 : 5.404$ beam partials + ovality beating + wooden tap + FDN gallery reverb)
    over an ultra-quiet (`-38 dB`) resonator-filtered breath of wind and quartz ticks.
  - *Standard* — an XPBD cloth mesh (`22 × 20` structural, shear, and 2-hop bending
    constraints with aerodynamic normal pressure and traveling flutter waves), automatically
    pairing a weathervaning Roman *Vexillum* in oxide-crimson with classical busts and a
    raw unbleached-linen *Pennant* elsewhere.
- **Coupled rendering.** Full-detail rasterized meshes and dynamic bronze/cloth witnesses
  write HDR color and linear ray distance; `SandRayPS` marches a bisection-refined sub-voxel
  sand SDF (`SandBuildSdfCS` + `SandSmoothSdfCS`) against `MeshDistTex` and outputs
  `SV_Depth` so airborne grains, wind contour ribbons, and the 12 medium-gray vitrine
  border lines occlude accurately in pure `#000000` space.

