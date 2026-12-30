# Kallista · Caustic

*A shape of slower time.*

---

Most rooms in *Kallista* use light to look at something else—sand, water, ink, cordage, soap film, number. **Caustic** enters a pitch-black optical darkroom where light itself is the medium, and the glass is nearly invisible except by what it does to time.

## The Physics

A piece of crown or flint glass has no moving parts. Its sole property is that light travels more slowly inside it than in air, and slightly more slowly for violet than for red:

$$n(\lambda) = A + \frac{B}{\lambda^2}$$

Every frame, Direct3D 11 compute shaders launch `24,576` stratified spectral photons across $[392\text{ nm}, 702\text{ nm}]$ through up to `24` exact analytical surface encounters—accumulating millions of rays over time directly in unclipped **CIE 1931 $2^\circ$ XYZ** tristimulus space before constant-luminance gamut mapping to sRGB:

1. **Snell refraction & Cauchy dispersion** — Crown (`BK7`) and dense flint (`SF11` / `F2`) elements bend each wavelength by its own angle, fanning white slits into continuous prismatic ribbons and recombining them downstream.
2. **Polarization-aware Fresnel splitting & Total Internal Reflection** — Each ray carries separate $s$- and $p$-polarized power through unbiased Russian-roulette reflection/transmission splits, naturally producing Brewster-angle suppression, internal raindrop rainbows, and lossless whispering-gallery circulation above $\theta_c = \arcsin(1/n)$.
3. **Optical catastrophes** — Wherever the ray-mapping Jacobian vanishes ($\det \partial x / \partial u = 0$), faint darkroom mist condenses spontaneously into razor-sharp folds ($A_2$) and cusps ($A_3$)—from spherical-aberration horns to the classic nephroid inside a semicircular mirror.

## Five Optical Benches

- **Newton's Experimentum** — A collimated white slit enters an upright flint prism near minimum deviation, fans into a pure spectrum, converges through a crown biconvex lens, and passes through an inverted second prism toward recombination.
- **Catastrophe Bench** — An echelon of crown and flint lenses plus an on-axis crystal sphere sculpts four non-overlapping two-sided $A_3$ cusps and crossing dispersion sheets across the darkroom.
- **Descartes' Raindrop** — A narrow grazing sunbeam strikes Descartes' stationary impact zone ($b \approx 0.86 R$) on a clear water drop, reflecting off the back wall to send the $42^\circ$ primary rainbow sweeping back across eleven units of darkness.
- **Teacup Nephroid** — Parallel light fills a semicircular front-surface silvered mirror, folding into the two-arched nephroid envelope and central cusp you see at the bottom of a sunlit coffee cup.
- **Whispering Gallery** — A narrow shaft enters the monolithic coupler prism of a heavy-flint resonator disk, orbiting around the perimeter via sustained Total Internal Reflection before coupling out as a $30^\circ$ spectral plume.

## Sound

A 48 kHz **Benjamin Franklin glass armonica** synthesizer voices six crystal bowls tuned in stacked Lydian fifths (`C4 – G4 – D5 – A5 – E6 – B6`) with characteristic `2.32x` inharmonic wineglass shimmer and a four-line Householder reverb chamber, swelling gently as dispersion widens or as your hand rubs a lens across the bench.

## Controls

- **Drag inside** any prism, lens, sphere, or mirror (`< 72%` radius) to slide it across the optical bench.
- **Drag the outer rim** (`72%–128%` radius) of any element to rotate it and steer its focal cusps in real time.
- **Drag the dark background** to move and aim the incident light beam.
