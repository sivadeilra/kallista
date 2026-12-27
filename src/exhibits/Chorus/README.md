# Kallista · Chorus

*Part I of a three-exhibit meditative triptych: **Chorus** (listen / come into phase) → [**Circle Limit**](../CircleLimit/README.md) (see / contemplate the infinite) → [**Mandala**](../Mandala/README.md) (settle / accept dissolution).*

---

**Essence:** a sky of oscillators, each with its own natural pitch, discovering a shared
rhythm. Incoherence condenses into rolling waves of synchrony; spiral cores and *chimera
states* (coexisting order and chaos) drift and breathe.

**Pillars:** music (entrainment, a chorus finding its key; overtone drones) · meditation
(coherence, breath, cardiac/neural synchrony) · nonlinear dynamics.

**Mathematics.** A 2-D field of phase oscillators $\theta(x,t) \in [0, 2\pi)$. The classic
Kuramoto model with a coupling kernel $K$:

$$\frac{d\theta_i}{dt} = \omega_i + \sum_j K(|i-j|) \sin(\theta_j - \theta_i)$$

- `omega_i` — intrinsic frequency, drawn from a distribution $g(\omega)$ (Lorentzian/Gaussian).
- Local coupling → travelling phase waves & spiral defects. **Nonlocal** coupling
  (a ring/annular kernel, the same shape Lenia convolves with) → **chimera states**: a
  region locks while its neighbours remain incoherent (Kuramoto & Battogtokh 2002; Abrams &
  Strogatz 2004).
- Order parameter (local coherence) $r e^{i\psi} = \langle e^{i\theta} \rangle$ over the
  kernel; `r` in $[0,1]$ measures how synchronized a neighbourhood is and drives
  brightness/desaturation alongside live overtone synthesis.

**Literature:** Y. Kuramoto, *Chemical Oscillations, Waves, and Turbulence* (1984);
S. Strogatz, *Sync* (2003) and "From Kuramoto to Crawford" (*Physica D*, 2000); Abrams &
Strogatz, "Chimera states for coupled oscillators" (*PRL* 2004); Winfree, *The Geometry of
Biological Time*; Panaggio & Abrams review (2015).

**GPU approach:**
- Field = single-channel phase texture (`R16F` / `R32F`), ping-pong, toroidal wrap sampler,
  paired with a static `omega_i` frequency texture.
- Step shader: convolve $e^{i\theta}$ (cos & sin accumulators) with the coupling kernel to
  obtain the local mean field $(r, \psi)$, then integrate $\theta \mathrel{+}= \Delta t(\omega + K r \sin(\psi - \theta))$.
- Colorize: periodic phase hue wheel modulated in value/saturation by local coherence $r$,
  with bright-pass bloom and tonemapping.
