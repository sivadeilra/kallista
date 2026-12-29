# Kallista · Soap Bubble

*Prime spokes, composite membranes, and Plateau's law.*

---

Where **[Hailstone](../Hailstone)** follows the additive/multiplicative collisions of $3n + 1$ down a cycle-free drainage tree, **Soap Bubble** turns the **Fundamental Theorem of Arithmetic** into a cellular froth.

## The Construction

Walk the positive integers $N = 1, 2, 3, \dots$ in order:

1. **Skip monochromatic numbers** — $1$ and pure prime powers $p^e$ ($2, 3, 4, 5, 7, 8, 9, 11, 13, 16\dots$) lay down no cross-boundaries on their own.
2. **Prime-power spokes** — Whenever a polychromatic integer $N = p_1^{a_1} p_2^{a_2} \cdots p_k^{a_k}$ ($k \ge 2$) needs a prime power $p^e$, ensure the radial chain of vertices from the origin exists:
   $$\text{Origin }(1) \longrightarrow v_p(1) \longrightarrow v_p(2) \longrightarrow \dots \longrightarrow v_p(e)$$
   Each chain link carries rest length proportional to $\ln p$ while active prime chains repel one another radially around $360^\circ$.
3. **Recursive bisection & Plateau relaxation** — Tracing $N$'s outward-bowed boundary between its terminal prime powers $\{v_{p_i}(a_i)\}$ across the live foam **recursively subdivides** every crossed bubble into two disjoint daughter chambers (or buds a fresh peripheral chamber when reaching into open space). Repulsion and capillary meniscus attraction then relax all chambers into $120^\circ$ Plateau contact along exact curved Apollonius septa, raytraced analytically with multi-wavelength thin-film interference.
4. **Popping & high-energy coalescence** — Periodically (controlled by *Pop Rate*, or whenever you click a bubble or shared wall), a thin aged surface ruptures in a spray of Culick mist droplets:
   - **Shared septum pop:** Unites the two adjacent bubbles into one larger bubble that oscillates through prolate–oblate Rayleigh–Plateau capillary modes and jostles its neighbors before settling into a new minimal-energy conformation.
   - **Outer dome pop:** Disrupts the outer chamber completely, letting neighboring bubbles surge into the vacated space.

## Sound

Every prime $p$ voices its pure overtone ratio $p / 2^{\lfloor \log_2 p \rfloor}$ ($2:1$ octave, $3:2$ fifth, $5:4$ major third, $7:4$ harmonic seventh, $11:8$, $13:8\dots$), while each surface rupture triggers a crisp upward Minnaert Helmholtz bubble-pop chirp.

## Controls

- **Click** any shared wall to pop it and unite its two bubbles, or click an outer dome to burst it.
- **Drag** to tilt and orbit the 3-D analytical soap-dome cluster from any angle.
- **Scaffold** toggles between *Pure Soap*, *Whisper Spokes*, and *Prime Scaffold* to inspect the underlying $v_F$ chains.
