# Kallista · Soap Bubble

*Prime spokes, composite membranes, and Plateau's law.*

---

Where **[Hailstone](../Hailstone)** follows the additive/multiplicative collisions of $3n + 1$ down a cycle-free drainage tree, **Soap Bubble** turns the **Fundamental Theorem of Arithmetic** into a cellular froth.

## The Construction

Walk the positive integers $N = 1, 2, 3, \dots$ in order:

1. **Skip monochromatic numbers** — $1$ and pure prime powers $p^e$ ($2, 3, 4, 5, 7, 8, 9, 11, 13, 16\dots$) lay down no cross-ropes on their own.
2. **Prime-power spokes** — Whenever a polychromatic integer $N = p_1^{a_1} p_2^{a_2} \cdots p_k^{a_k}$ ($k \ge 2$) needs a prime power $p^e$, ensure the radial chain of vertices from the origin exists:
   $$\text{Origin }(1) \longrightarrow v_p(1) \longrightarrow v_p(2) \longrightarrow \dots \longrightarrow v_p(e)$$
   Each chain link carries rest length proportional to $\ln p$, so $v_p(e)$ sits near radius $e \ln p = \ln(p^e)$—placing $2^9 = 512$, $3^6 = 729$, and $449^1 = 449$ on a common frontier rather than letting $2^k$ outrun every single-power prime. Active prime chains repel one another radially around the circle to fill $360^\circ$.
3. **Flexible soap membranes** — Connect the terminal prime-power vertices $\{v_{p_i}(a_i)\}$ of $N$ with zero-rest-length surface-tension boundaries ($T\,\partial_s^2 \mathbf{x} + \mathbf{f}_{\text{out}} = \mathbf{0}$) stabilized by Gibbs–Marangoni nonlinear elasticity. A smooth $C^\infty$ repulsion core at the origin together with Young–Laplace normal pressure inflates every boundary outward away from $1$ into a convex meniscus, shaded with Fresnel thin-film interference across its lunette.
   - **Plateau Cells ($120^\circ$)** *(default)*: Two-prime numbers ($\omega(N) = 2$: $6, 10, 12, 14, 15, 18\dots$) form single catenary arches; numbers with three or more distinct prime factors ($\omega(N) \ge 3$: $30, 42, 60, 66, 70, 210\dots$) nucleate a floating Steiner/Plateau junction tethered to all $k$ terminals, settling toward $120^\circ$ soap-film borders with zero duplicate edges.
   - **Pairwise Catenaries**: Connects terminal pairs directly around the cell perimeter, stratifying internal pressure across shared bays into nested lamellae.

## Sound

Every prime $p$ *is* an overtone partial $p / 2^{\lfloor \log_2 p \rfloor}$ ($2:1$ octave, $3:2$ fifth, $5:4$ pure major third, $7:4$ harmonic seventh, $11:8$, $13:8\dots$). As each composite $N$ snaps a fresh bubble arch into place—or when you click any spoke or arch—its prime factorization rings as a pure just-intonation glass chord.

## Controls

- **Drag** to tilt and orbit the planar cluster into a 3-D vaulted glass dome.
- **Click** any prime spoke or soap arch to pluck its harmonic family and send a physical ripple across incident films.
- **Form** switches between *Live Genesis*, settled *Sparse Cells* / *Rose Window* / *Dense Lattice* stages, and *Vaulted Dome (3D)*.
