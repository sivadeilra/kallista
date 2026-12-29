# Kallista · Hailstone

> *What climbs on three falls home on two.*

---

## 1. The Mystery

In 1937, Lothar Collatz wrote down an arithmetic rule simple enough to explain to a child:

$$T(n) = \begin{cases} n / 2 & \text{if } n \text{ is even,} \\ 3n + 1 & \text{if } n \text{ is odd.} \end{cases}$$

Start at any positive integer $n$ and iterate. Start at $12$ and the orbit falls politely: $12 \to 6 \to 3 \to 10 \to 5 \to 16 \to 8 \to 4 \to 2 \to 1$. Step one integer over to $27$ and the ground vanishes: $27$ is hurled upward across $111$ steps, climbing all the way to **$9{,}232$**—like an ice pellet caught in the violent updrafts of a cumulonimbus thunderhead—before abruptly losing buoyancy and plunging down the dyadic chute $16 \to 8 \to 4 \to 2 \to 1$.

Why has this rule resisted proof for nearly a century? Because $\times 3 + 1$ and $\div 2$ speak **incommensurable** arithmetic languages ($\log_2 3 \approx 1.5849625\dots$ is irrational): every odd step scrambles binary carries across base-$2$ digits while multiplying magnitude by $3$, and every even step strips trailing binary zeros.

*Hailstone* turns that tension—wild local unpredictability inside universal global return—into a living sculpture and acoustic instrument.

---

## 2. Six Isomorphic Forms, Live Genesis & Slow Metamorphosis

Rather than drawing a static diagram, *Hailstone* constructs the exact directed Collatz convergence graph (~$56{,}000$ unique integer nodes uniting dense integers with famous extreme record-holders up to $n = 837{,}799$, whose flight lasts $524$ steps) and computes the exact **upstream tributary flux** of every branch.

Because every integer keeps its exact identity across six coordinate embeddings, **Auto Metamorphosis** spends ~80% of its time gliding along slow, $C^2$-continuous quintic transitions (`Morph` slider: `2s`–`45s`, defaulting to `22s`) so the eye can lock onto a branch and follow its mathematical rearrangement:

1. **Electrostatic (Grow & Full)** *(Free-Space 2-D Springs & Masses)* — Pins only $1$ at $(0, 0)$ with zero ring constraints. In **Electrostatic (Grow)**, integers $k = 2, 3, 4, \dots$ bud outward from $1$ as free 2-D charged masses connected by Newton-third-law Hooke springs and willow bending stiffness inside a 5-level Gaussian pyramid Coulomb field ($\mathbf{E} = -\nabla \Phi$), letting dense clusters puff open while long rivers meander organically into empty dark bays.
2. **Concentric Rings** *(Hop-Distance Mandala)* — Locks radius strictly to hop count $D = \tau(n)$ around $1$; tweening between **Concentric Rings** and **Electrostatic** visibly unclamps the hop-rings into relaxed spring equilibrium.
2. **Watershed** *(3-D Torsion Arbor)* — Lifts the 2-D concentric rings into 3-D space above the root pedestal $1$, fanning primary boughs at the golden angle and higher twigs by mod-$6$ residue ($n \equiv 1, 3, 5 \pmod 6$) so the great asymmetric continents of the Collatz graph—including the $9{,}232 \to 40 \to 16 \to 1$ super-basin—emerge on their own.
3. **Cyclone** *(Logarithmic Pitch-Class Funnel)* — Maps height to $\log_2 n$, radius to stopping time, and azimuth to $\operatorname{frac}(\log_2 n)$. Every pure power of two ($1, 2, 4, 8, 16, 32, \dots$) snaps onto a **vertical golden lightning spire** up the hollow eye while tributaries whirlpool tangentially into it.
4. **Altitude** *(Stopping-Time vs. $\log_2 n$ Flight Cloud)* — Unrolls hop distance horizontally against true logarithmic altitude $\log_2 n$ vertically, turning $3n+1$ climbs and $n/2$ descents into sawtooth mountain spires descending down the diagonal $2^k$ glide-slope to $1$.
5. **Dyadic** *(2-Adic Binary Suffix Rose)* — Maps each integer's odd core through Van der Corput base-$2$ bit-reversal, rearranging numbers from *how long they take to reach $1$* into *what binary digits they end with*.
6. **Plume** *(3-D Swept Seaweed Frond)* — Lifts opposing odd/even curvatures into a sweeping bioluminescent 3-D frond.
7. **Holomorphic** *(Chamberland's Complex Fatou Sea)* — Evaluates Marc Chamberland's (1996) holomorphic continuation $f(z) = \frac{1}{4}\big(2 + 7z - (2 + 5z)\cos(\pi z)\big)$ on $\mathbb{C}$, where $\{1, 4, 2\}$ is a genuine attracting periodic orbit ($|\Lambda| = \frac{3}{4} < 1$) surrounded by turquoise Fatou lagoons and feathered sapphire Baker lobes.

---

## 3. Acoustic Truth: The Circle of Fifths in $3n + 1$

The sound in *Hailstone* (`48 kHz` real-time synthesis) is not decorative underscoring; it is an exact isomorphism between Collatz arithmetic and Pythagorean harmony:

- Dividing by **$2$** ($n \to n/2$) shifts $\log_2 n$ by $-1$ — a **pure $2:1$ musical octave** (zero change in pitch class $\operatorname{frac}(\log_2 n)$).
- Multiplying by **$3$** and halving ($n \to (3n+1)/2$) shifts $\log_2 n$ by $+\log_2(3/2) + \log_2(1 + \frac{1}{3n})$ — a **pure $3:2$ Pythagorean fifth** ($701.96$ cents), perturbed upward by a tiny "$+1$ comma" that vanishes at high altitude and bends pitch noticeably only near the ground.

As each **Featured Hailstone** (*Voyage* selector, or **click any branch in 3-D** to pluck its integer!) races down to $1$, a 4-octave Shepard-folded harmonic voice plays $\operatorname{frac}(\log_2 n)$ over a quiet bed of stacked $3:2$ fifths, resolving into a warm low $D_2$–$A_2$ cadence when the stone strikes $1$.

---

## 4. Literature

- L. Collatz (1937), unpublished notebooks; J. C. Lagarias, *The Ultimate Challenge: The $3x+1$ Problem* (AMS, 2010).
- M. Chamberland, "An update on the $3x+1$ problem" / holomorphic extension (*Dynamics of Continuous, Discrete and Impulsive Systems*, 1996).
- S. Letherman, D. Schleicher, and R. Wood, "The $(3n+1)$-Problem and Holomorphic Dynamics" (*Experimental Mathematics* 8(3), 1999).
- T. Tao, "Almost all orbits of the Collatz map attain almost bounded values" (*Forum of Mathematics, Pi*, 2022).
