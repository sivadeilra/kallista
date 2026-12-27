# Kallista · Circle Limit

*Part II of a three-exhibit meditative triptych: [**Chorus**](../Chorus/README.md) (listen / come into phase) → **Circle Limit** (see / contemplate the infinite) → [**Mandala**](../Mandala/README.md) (settle / accept dissolution).*

---

**Essence:** an infinite regular tiling $\{p, q\}$ of the hyperbolic plane, drawn in the
Poincaré disk, drifting endlessly inward under a slow hyperbolic isometry — a bottomless
zoom that never repeats and never ends.

**Pillars:** abstract art history (M. C. Escher's *Circle Limit* I–IV; his 1954
correspondence with the geometer H. S. M. Coxeter) · geometry (hyperbolic tessellation,
triangle groups) · meditation (the infinite regress toward the boundary at infinity).

**Mathematics.** The Poincaré disk model of the hyperbolic plane $\mathbb{H}^2$. A regular
$\{p, q\}$ tiling ($p$-gons, $q$ around each vertex) exists precisely when

$$\frac{1}{p} + \frac{1}{q} < \frac{1}{2}$$

Rendering per-pixel by **folding into the fundamental triangle** of the $(2, p, q)$
reflection (Coxeter) group: reflect the sample point across the three mirror geodesics
repeatedly until it lands in the fundamental domain; the number/parity of reflections and
the barycentric position give tile identity and interior coordinates. Geodesics in the disk
are circular arcs meeting the unit circle at right angles; reflections are circle
inversions. Endless drift composes a hyperbolic Möbius translation
$z \mapsto (z + a)/(1 + \bar{a}z)$, $|a| < 1$.

**Literature:** H. S. M. Coxeter, "The Non-Euclidean Symmetry of Escher's Picture *Circle
Limit III*" (*Leonardo*, 1979) and *Introduction to Geometry*; Douglas Dunham, "Creating
Repeating Hyperbolic Patterns"; Thurston, *Three-Dimensional Geometry and Topology*;
Needham, *Visual Complex Analysis*.

**GPU approach:**
- Stateless fullscreen pixel shader driven by continuous hyperbolic isometry; precomputes
  the three mirror geodesics of the $(2,p,q)$ fundamental triangle and folds via iterated
  circle inversion.
- Colors by reflection parity, hyperbolic ring index, and fundamental-domain coordinates
  with anti-aliased geodesic edges and gentle boundary bloom. Pairs with
  [*Penrose*](../Penrose): two "impossible" tilings — aperiodic-Euclidean vs.
  regular-hyperbolic.
