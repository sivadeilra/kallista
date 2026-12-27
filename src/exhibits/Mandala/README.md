# Kallista · Mandala

*Part III of a three-exhibit meditative triptych: [**Chorus**](../Chorus/README.md) (listen / come into phase) → [**Circle Limit**](../CircleLimit/README.md) (see / contemplate the infinite) → **Mandala** (settle / accept dissolution).*

---

**Essence:** grains fall at a single point and topple outward in cascading avalanches;
from pure counting emerges a vast fourfold fractal mandala. Then — in the Tibetan manner —
it is swept away and begun again.

**Pillars:** mathematics (self-organized criticality; the Abelian sandpile group) ·
meditation (the Tibetan sand mandala: made grain by grain, then deliberately dissolved —
impermanence, non-attachment).

**Mathematics.** Grid of integer heights $z(x,y)$. A site with $z \ge 4$ *topples*:
$z \mathrel{-}= 4$ and each of its four orthogonal neighbours increments by $1$ (grains
leave the boundary). Stabilizing a large pile of $N$ grains at the origin yields a
striking self-similar fractal:

- **Abelian property (Dhar 1990):** the final stable configuration is independent of the
  order of topplings — so *all* unstable sites can topple in parallel on the GPU.
- The recurrent configurations form the *sandpile group*, whose identity element is itself
  an intricate fractal image.
- Scaling limit: large-$N$ sandpiles converge to a fractal governed by Apollonian / PDE
  structure (Pegden & Smart 2013), while avalanche sizes follow power-law statistics
  (Bak, Tang, Wiesenfeld 1987).

**Literature:** Bak, Tang & Wiesenfeld, "Self-organized criticality" (*PRL* 1987); Deepak
Dhar, "Self-organized critical state of sandpile automaton models" (*PRL* 1990); Levine &
Propp, "What is a sandpile?" (*Notices AMS*, 2010); Pegden & Smart, "Convergence of the
Abelian sandpile" (*Duke Math. J.*, 2013).

**GPU approach:**
- Exact integer `R32_UINT` ping-pong height textures updated in parallel via the Abelian
  property across many sub-steps per frame, paired with bloom on active cascades and a
  cyclical sweep back to emptiness.
