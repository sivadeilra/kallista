using System.Text.RegularExpressions;
using SkiaSharp;

internal enum SigilKind
{
    VitrineWind,
    VitrineSurf,
    AsemicScript,
    OscillatorRing,
    PoincareDisk,
    RiverStrata,
    VectorCurrents,
    FlowVortices,
    PaperRibbons,
    LeniaOrb,
    SandpileMandala,
    PenroseStar,
    Tessellation,
    SlimeNetwork,
    SlimeEcosystem,
    GaltonBell,
    EndlessShaft,
    MacrameKnot,
    HailstoneArbor,
    SoapFoam,
    PrismCaustic,
    CraquelureVessel,
    FrostCrystal,
    StrangeAttractor,
    GenericGem,
}

internal sealed class ExhibitEntry
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required string Medium { get; init; }
    public required string DocentPlacard { get; init; }
    public required string WatchFor { get; init; }
    public required string InteractionHint { get; init; }
    public required SigilKind Sigil { get; init; }
    public required SKColor Accent { get; init; }
    public required string DirectoryPath { get; init; }
    public string? StudioNotesMarkdown { get; init; }
}

internal sealed class CuratedTour
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Epigraph { get; init; }
    public required string Description { get; init; }
    public required IReadOnlyList<string> ExhibitIds { get; init; }
}

internal static class ExhibitCatalog
{
    private sealed record CuratedMeta(
        string Title,
        string Subtitle,
        string Medium,
        SigilKind Sigil,
        SKColor Accent,
        string Placard,
        string WatchFor,
        string Interaction);

    private static readonly Dictionary<string, CuratedMeta> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Leeward"] = new(
            "Leeward",
            "What the wind puts down.",
            "3-D Navier–Stokes wind · aeolian sand & snow · modal bronze chimes · museum scans",
            SigilKind.VitrineWind,
            new SKColor(214, 174, 118),
            "Inside an austere wireframe vitrine floating in pure black space, museum marble busts and indifferent dark-basalt Platonic solids weather gusts, laminar calms, and scouring gales arriving from outside the frame. As afternoon shadows lengthen, the stone monuments themselves crumble from the top down into sand of their own color and blow out into the void—while the chimes and standard remain to bear witness.",
            "Watch Caesar face 15° into the oncoming wind as Tyndall dust shafts slice behind his brow, and notice how the chimes and crimson vexillum endure untouched through the swept empty beat.",
            "Drag to orbit the vitrine · Switch Medium between Sand and Snow, or trigger Dissolve Now under Cycle."),

        ["Littoral"] = new(
            "Littoral",
            "What the sea takes back.",
            "Shallow-water swash & backwash · capillary wetness · sea-chimes · persistent starfish",
            SigilKind.VitrineSurf,
            new SKColor(106, 182, 184),
            "The intertidal companion to Leeward. Ocean wave sets roll in from the seaward border, shoal up an erodible foreshore around sculptures and basalt polyhedra, leave darkened glossy rims on stone and sand, and draw back out to sea. At king tide the monuments subside into wet sand bars—while a five-armed coral starfish keeps creeping unhurriedly across every tableau.",
            "Follow the starfish along the foreground swash line: it flattens gently when a fast bore washes over it, glistens wet on retreat, and never resets between scenes.",
            "Drag to orbit · Try Aegean Marble or Volcanic Shore palettes, or trigger King-Tide Now."),

        ["Hailstone"] = new(
            "Hailstone",
            "What climbs on three falls home on two.",
            "Collatz 3n+1 metamorphosis · electrostatic rings · 3:2 fifths",
            SigilKind.HailstoneArbor,
            new SKColor(226, 178, 102),
            "Fifty-six thousand integer nodes and 327,680 live sparks spend most of their life slowly morphing across six exact embeddings: concentric hop-distance rings repelling electrostatically around 1, a 3-D torsion watershed, a logarithmic cyclone, a sawtooth altitude cloud, a 2-adic binary rose, and an abyssal plume—plus Chamberland's holomorphic Fatou sea.",
            "Try Electrostatic (Grow) to watch free-space springs and charges bud outward from the single pinned point 1, or watch Auto Metamorphosis unclamp Concentric Rings into relaxed spring equilibrium.",
            "Adjust Morph (2s–45s) · Drag to orbit · Click any branch to pluck its integer trajectory."),

        ["SoapBubble"] = new(
            "Soap Bubble",
            "Prime bisection, thin-film domes, and popping coalescence.",
            "Analytical Apollonius soap domes · recursive bisection · Minnaert pop & just-intonation chords",
            SigilKind.SoapFoam,
            new SKColor(156, 214, 232),
            "Composite integers trace boundaries across logarithmic prime-power chains, recursively bisecting existing soap chambers into disjoint bubbles that relax into 120° Plateau contact along curved Apollonius septa. As aged films thin and pop, adjacent bubbles unite in a high-energy capillary slosh—or burst into mist—keeping the cluster airy and alive.",
            "Watch a shared internal wall pop into Culick mist droplets as two chambers snap into a wobbling oval and settle into one larger bubble, or switch Scaffold to Prime Scaffold to reveal the radiating prime chains.",
            "Click any shared wall to unite two bubbles (or an outer dome to burst it) · Drag to orbit in 3-D · Adjust Pop Rate."),

        ["Caustic"] = new(
            "Caustic",
            "A shape of slower time.",
            "CIE 1931 XYZ photon tracing · Cauchy dispersion · Fresnel polarization · glass armonica",
            SigilKind.PrismCaustic,
            new SKColor(196, 214, 246),
            "Inside a pitch-black optical darkroom, crown and flint prisms, spherical lenses, raindrops, silvered mirrors, and whispering-gallery microresonators bend millions of spectral photons solely by slowing light down. Where the ray mapping folds back on itself, faint mist condenses into razor-sharp cusps, nephroids, and 42° Descartes rainbows.",
            "Try Newton's Experimentum to watch dispersed colors recombine, Descartes' Raindrop for the returning 42° rainbow, or Whispering Gallery for sustained total internal reflection.",
            "Drag inside any optic to slide it · Drag its outer rim to rotate · Drag dark space to aim the beam."),

        ["Craquelure"] = new(
            "Craquelure",
            "How tension remembers order.",
            "Isotropic Cauchy–Born stress tensor · 90° T-junctions · Kintsugi gold · singing porcelain",
            SigilKind.CraquelureVessel,
            new SKColor(162, 198, 184),
            "As a freshly fired celadon glaze cools on its ceramic body, traction-free walls along early Iron Wire fissures relax perpendicular tension while keeping parallel tension high—steering every younger Gold Thread crack smoothly into a 90° T-junction, while freshly cooled vessels ring with crystalline kai-pian pings.",
            "Compare Song Ge Celadon's two-stage Gold Thread & Iron Wire crazing against Kintsugi 24k gold repairs, 120° Columnar Basalt, and View → Photoelastic stress fringes.",
            "Click anywhere to apply a cold-drop fracture shock · Drag to brush gold lacquer, tea, or cobalt ink."),

        ["Frost"] = new(
            "Frost",
            "Letters sent from heaven.",
            "Hexagonal Reiter/Gravner–Griffeath ice growth · Eisblumen hoarfrost · Rheinberg darkfield · celesta",
            SigilKind.FrostCrystal,
            new SKColor(172, 216, 248),
            "Where Craquelure watches cooling break a solid apart, Frost watches cooling condense invisible water vapor into six-fold crystal architecture. Falling through shifting temperature and humidity strata, each snow crystal records an atmospheric diary from hexagonal prism core to 60° fern dendrites—paired with arching Eisblumen frost plumes creeping across midnight glass.",
            "Compare Nakaya's four-stratum Sky Letter against Bentley 1902 silver darkfield, straight-faceted Hexagonal Prism Plates, Twelve-Rayed Twins, and Windowpane Hoarfrost.",
            "Drag to exhale a warm breath plume and watch frost re-colonize the cleared trail · Click glass to nucleate new shoots."),

        ["Almost"] = new(
            "Almost",
            "Writing with everything except meaning.",
            "Procedural paleography · Zipfian lexicon · live pen kinematics",
            SigilKind.AsemicScript,
            new SKColor(216, 202, 176),
            "Each page invents a handwriting—its slant, nib, loopiness, an alphabet of twenty-odd glyphs, and a lexicon obeying the unequal word-frequency statistics of real language—then writes line after justified line at the pace of a human hand. Aimed squarely at the half-second before recognition, where the eye refuses to stop trying to read.",
            "Notice how short 'function words' recur several times per line and margins hold steady—statistical structure doing all the work of legibility without a single semantic referent.",
            "Let a full page finish its final line, or cycle scripts and inks on the toolbar."),

        ["Sinnet"] = new(
            "Sinnet",
            "Order that holds itself up.",
            "Braid-group topology · Verlet cord drape · capsule fiber shading",
            SigilKind.MacrameKnot,
            new SKColor(204, 168, 134),
            "Everywhere else in the gallery, order emerges statistically from fields and grains and is always temporary. A knot is the opposite: discrete, exact, and load-bearing. Square knots cancel twist; spiral sinnets accumulate it down through every subsequent band and into the loose swaying fringe.",
            "Switch Reading to Twist to watch accumulated topological rotation travel like an inheritance from an upper spiral down into a lower cluster—especially in the Quest scene.",
            "Click and drag across the hanging panel to brush and sway the knotted body and free fringe."),

        ["Erosion"] = new(
            "Erosion",
            "The river remembers.",
            "Hydraulic incision · differential rock strata · sediment fans & sea delta",
            SigilKind.RiverStrata,
            new SKColor(188, 138, 102),
            "Rain falls on rising stratified stone. Nothing here is drawn: every dendritic canyon, bench, cliff, and alluvial delta is the residue of water that has already passed. Hard strata hold vertical walls while soft beds retreat, intersecting two kinds of geological memory.",
            "Watch abandoned river courses persist high on canyon terraces long after the thin bright film of water captures a steeper path to the sea.",
            "Drag to orbit the rising massif and adjust uplift, rainfall, and sea level."),

        ["Repose"] = new(
            "Repose",
            "The same sand, never the same shape.",
            "6,000-disc DEM granular physics · endless vertical chambers · grain memory",
            SigilKind.EndlessShaft,
            new SKColor(212, 166, 108),
            "One conserved body of six thousand physical grains falls forever down an infinite vertical shaft of chambers. One chamber imposes a Gaussian bell, the next splits or colors the stream, a stone lee piles a dune, and a bleacher erases their history before the floor opens again.",
            "Follow colored tracer populations as they segregate on angled baffles and remix through pin lattices—meaning written temporarily onto indifferent sand.",
            "Click/drag to deflect falling grains, and listen to collision impulses ring as granular acoustics."),

        ["Quincunx"] = new(
            "Quincunx",
            "Chance becoming law.",
            "Galton lattice · binomial walk · Central Limit Theorem",
            SigilKind.GaltonBell,
            new SKColor(198, 178, 132),
            "Grains pour through a quincunx lattice of pins, making one binary left/right decision at every row. Out of pure independent coin-flips, the Gaussian bell curve assembles itself one grain at a time—then lifts and pours anew under altered board geometries.",
            "Compare a fair board's clean Gaussian against twin apertures or reflecting walls that fold the distribution back upon itself.",
            "Switch board presets and bias to reshape the limiting law in real time."),

        ["Chorus"] = new(
            "Chorus",
            "Listen / come into phase.",
            "2-D nonlocal Kuramoto oscillator field · chimera states · overtone drone",
            SigilKind.OscillatorRing,
            new SKColor(136, 164, 222),
            "First room of the Meditative Triptych. Thousands of oscillators, each carrying its own natural frequency, pull gently on their neighbors through a ring kernel. Out of discord condense rolling phase waves, pinwheel defects, and chimera states—islands of locked unison floating inside a sea of chaos.",
            "Under Ring coupling at intermediate strength, watch bright coherent islands coexist indefinitely beside shimmering incoherent regions while the overtone drone locks into consonance.",
            "Click or drag to stamp a 'tuning fork' of shared phase and watch synchrony radiate outward."),

        ["CircleLimit"] = new(
            "CircleLimit",
            "See / contemplate the infinite.",
            "Hyperbolic {p, q} Coxeter reflection folding · Poincaré disk · Möbius drift",
            SigilKind.PoincareDisk,
            new SKColor(142, 194, 210),
            "Second room of the Meditative Triptych, after Escher and Coxeter. An infinite regular tessellation of the hyperbolic plane drifts seamlessly under Möbius isometries—a bottomless journey where every tile is the same hyperbolic size, crowding delicately toward the boundary circle at infinity.",
            "Notice how vertex valences impossible in flat Euclidean space ({7,3}, {5,4}, {8,3}) tile without distortion when straight lines become orthogonal circular geodesics.",
            "Click and drag directly inside the disk to swim through hyperbolic space."),

        ["Mandala"] = new(
            "Mandala",
            "Settle / accept dissolution.",
            "Abelian sandpile group · self-organized criticality · cyclical sweep",
            SigilKind.SandpileMandala,
            new SKColor(196, 152, 212),
            "Closing room of the Meditative Triptych. Grains drop onto an integer lattice; whenever a cell reaches four, it topples one grain to each neighbor. By Dhar's Abelian theorem, order of toppling never matters—out of pure counting emerges an intricate fourfold Apollonian mandala, which is then swept back to emptiness.",
            "Watch power-law avalanches ripple across scales in Rain mode, or watch a vast pile crystallize into sharp fractal filigree before dissolving.",
            "Click/drag to pour grains under the pointer and seed new avalanche cascades."),

        ["Lenia"] = new(
            "Lenia",
            "Continuous cellular life.",
            "Continuous-space/time kernel convolution · soliton organisms",
            SigilKind.LeniaOrb,
            new SKColor(122, 208, 168),
            "Conway's Game of Life generalized to continuous space, continuous time, and smooth annular neighborhoods. Soft-bodied mathematical creatures (*Orbium* and kin) glide, turn, oscillate, and divide across a dark nutrient field without a single discrete rule.",
            "Observe how survival depends on a razor-thin balance between annular growth kernels and exponential decay.",
            "Click/drag on the field to seed new organisms or nudge gliding solitons."),

        ["Physarum"] = new(
            "Physarum",
            "A brainless network finds the shortest road.",
            "Million-agent chemotaxis · trail diffusion & decay",
            SigilKind.SlimeNetwork,
            new SKColor(168, 208, 126),
            "Millions of blind agents do only three things: sense a chemical trail ahead, turn toward the stronger scent, and deposit a trace of their own. From local positive feedback, arteries condense, redundant loops wither, and living transport webs pulse across the dark.",
            "Adjust sensor angle and sensor distance slightly to watch tight vascular veins melt into honeycombs or mitotic waves.",
            "Interact with pointer forces and trail presets to rewire the living web."),

        ["PhysarumWorlds"] = new(
            "Physarum Worlds",
            "Competing species & ecological territories.",
            "Multi-species chemotaxis · attraction & repulsion",
            SigilKind.SlimeEcosystem,
            new SKColor(142, 202, 152),
            "Multiple Physarum populations share one territory with asymmetric chemical affinities—some species symbiotically braid their highways together while others chase, corral, or wall off rival colonies across shifting ecological borders.",
            "Watch non-reciprocal attraction/repulsion create perpetually chasing spiral fronts that never settle to static equilibrium.",
            "Explore ecosystem presets and pointer perturbations."),

        ["Strange"] = new(
            "Strange",
            "Deterministic chaos in two million embers.",
            "2,000,000 GPU particles · Lorenz, Aizawa & Thomas",
            SigilKind.StrangeAttractor,
            new SKColor(224, 144, 108),
            "Two million particles integrate 3-D nonlinear differential equations entirely on the GPU. Nearby trajectories diverge exponentially yet remain forever folded inside a bounded zero-volume manifold—tracing luminous strange attractors through slowly rotating space.",
            "Switch between Lorenz, Aizawa, Thomas, and Halvorsen to see how three simple polynomial terms sculpt radically different topologies.",
            "Cycle attractors, color palettes, and trail persistence on the top bar."),

        ["FlowField"] = new(
            "Flow Field",
            "Filamentary currents in curl noise.",
            "GPU curl-noise advection · 1M luminous trails",
            SigilKind.VectorCurrents,
            new SKColor(124, 176, 224),
            "Dense GPU particle streams ride divergence-free vector fields, gathering into silky rivers along separatrices and curling cleanly around incompressible eddies without ever clumping into sinks.",
            "Notice how divergence-free curl guarantees filaments thin and braid indefinitely rather than collapsing to points.",
            "Use pointer interaction and field controls to bend the current."),

        ["FlowWorlds"] = new(
            "Flow Worlds",
            "Multi-regime vector landscapes.",
            "Layered vector fields · vortex lattices & shear",
            SigilKind.FlowVortices,
            new SKColor(144, 162, 226),
            "An expanded study in transport: particles navigate composite velocity worlds combining vortex streets, shear bands, and breathing harmonic potentials.",
            "Watch how sharp shear layers roll up into chains of Kelvin–Helmholtz cats'-eye vortices.",
            "Switch world presets and palettes on the toolbar."),

        ["FlowFieldCpu"] = new(
            "Flow Field (Origin)",
            "The gallery's first sketch.",
            "SkiaSharp CPU canvas · Perlin ink ribbons",
            SigilKind.PaperRibbons,
            new SKColor(150, 156, 168),
            "Preserved as the earliest room in Kallista—before the move to Direct3D 11 compute shaders. Simple particles drift across a SkiaSharp canvas, laying down patient ink-like ribbons.",
            "Notice the tactile softness of CPU Skia stroke accumulation compared against the million-particle GPU rooms that followed.",
            "Press Space to pause or S to save a frame."),

        ["Penrose"] = new(
            "Penrose",
            "Order without repetition.",
            "Aperiodic Robinson deflation · golden ratio",
            SigilKind.PenroseStar,
            new SKColor(218, 186, 118),
            "An aperiodic tiling of kites and darts (or thick and thin rhombs) built by recursive golden-ratio subdivision: every finite patch repeats infinitely often across the plane, yet the whole pattern can never be shifted onto itself.",
            "Trace the decagonal stars and Ammann bars running unbroken across tiles that refuse translational symmetry.",
            "Adjust subdivision depth, palette, and edge styling."),

        ["Tiling"] = new(
            "Tessellation",
            "Crystallographic symmetries & duals.",
            "Euclidean wallpaper groups · Archimedean tilings",
            SigilKind.Tessellation,
            new SKColor(176, 188, 204),
            "A quiet study of periodic plane tessellations—exploring how simple rotational, mirror, and glide symmetries constrain every repeating pattern possible on a flat Euclidean floor.",
            "Compare periodic Euclidean rigidity here against Penrose's aperiodicity and Circle Limit's hyperbolic curvature.",
            "Cycle tessellation families and colorings on the toolbar."),
    };

    public static IReadOnlyList<ExhibitEntry> DiscoverAll(out string repoRoot)
    {
        repoRoot = FindRepoRoot();
        string exhibitsRoot = Path.Combine(repoRoot, "src", "exhibits");
        var list = new List<ExhibitEntry>();

        if (!Directory.Exists(exhibitsRoot))
            return list;

        foreach (string dir in Directory.GetDirectories(exhibitsRoot).OrderBy(Path.GetFileName))
        {
            string id = Path.GetFileName(dir);
            string csproj = Path.Combine(dir, $"{id}.csproj");
            if (!File.Exists(csproj)) continue;

            // Only include exhibits that have a built assembly (or are registered in Kallista.slnx)
            if (ExhibitLoader.ResolveExhibitDll(new ExhibitEntry
            {
                Id = id, Title = id, Subtitle = "", Medium = "", DocentPlacard = "",
                WatchFor = "", InteractionHint = "", Sigil = SigilKind.GenericGem,
                Accent = new SKColor(180, 180, 190), DirectoryPath = dir,
            }) is null)
            {
                continue;
            }

            string readmePath = Path.Combine(dir, "README.md");
            string? notes = File.Exists(readmePath) ? File.ReadAllText(readmePath) : ExtractXmlSummaryFallback(dir);

            if (Known.TryGetValue(id, out var m))
            {
                list.Add(new ExhibitEntry
                {
                    Id = id,
                    Title = m.Title,
                    Subtitle = m.Subtitle,
                    Medium = m.Medium,
                    DocentPlacard = m.Placard,
                    WatchFor = m.WatchFor,
                    InteractionHint = m.Interaction,
                    Sigil = m.Sigil,
                    Accent = m.Accent,
                    DirectoryPath = dir,
                    StudioNotesMarkdown = notes,
                });
            }
            else
            {
                // Auto-discovered exhibit contributed by a future AI peer!
                list.Add(new ExhibitEntry
                {
                    Id = id,
                    Title = id,
                    Subtitle = "Guest exhibit in the Kallista collection.",
                    Medium = "Interactive generative work",
                    DocentPlacard = notes ?? "A standalone exhibit discovered automatically in src/exhibits/.",
                    WatchFor = "Explore the controls along the top bar and interact with the canvas.",
                    InteractionHint = "Space pauses · S saves a screenshot · I toggles studio notes.",
                    Sigil = SigilKind.GenericGem,
                    Accent = new SKColor(190, 184, 168),
                    DirectoryPath = dir,
                    StudioNotesMarkdown = notes,
                });
            }
        }

        // Order with flagship & curated flow first, or clean alphabetical? Let's keep a thoughtful curatorial order
        // while keeping every room easy to scan!
        string[] preferredOrder =
        {
            "Leeward",
            "Littoral",
            "Caustic",
            "Craquelure",
            "Frost",
            "Hailstone",
            "SoapBubble",
            "Almost",
            "Sinnet",
            "Erosion",
            "Repose",
            "Quincunx",
            "Chorus",
            "CircleLimit",
            "Mandala",
            "Lenia",
            "Strange",
            "Physarum",
            "PhysarumWorlds",
            "Penrose",
            "Tiling",
            "FlowWorlds",
            "FlowField",
            "FlowFieldCpu",
        };

        return list
            .OrderBy(e =>
            {
                int idx = Array.FindIndex(preferredOrder, p => p.Equals(e.Id, StringComparison.OrdinalIgnoreCase));
                return idx >= 0 ? idx : 1000;
            })
            .ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<CuratedTour> GetCuratedTours(IReadOnlyList<ExhibitEntry> available)
    {
        var ids = new HashSet<string>(available.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> Filter(params string[] want) => want.Where(ids.Contains).ToList();

        var tours = new List<CuratedTour>
        {
            new()
            {
                Id = "vitrine-diptych",
                Title = "I · The Vitrine Diptych",
                Epigraph = "What the wind puts down, and what the sea takes back.",
                Description = "Two elemental rooms sharing one austere wireframe vitrine and five museum sculptures—weathered first by desert gales and dry silica, then by ocean surf and a patient creeping starfish.",
                ExhibitIds = Filter("Leeward", "Littoral"),
            },
            new()
            {
                Id = "meditative-triptych",
                Title = "II · The Meditative Triptych",
                Epigraph = "Entrain · behold · release.",
                Description = "Three rooms grounded in synchronization, hyperbolic geometry, and self-organized criticality: oscillators finding a common chord, Escher's infinite disk, and an Abelian sand mandala swept away.",
                ExhibitIds = Filter("Chorus", "CircleLimit", "Mandala"),
            },
            new()
            {
                Id = "grain-and-knot",
                Title = "III · Chance, Grain & Knot",
                Epigraph = "Statistical law versus topological structure.",
                Description = "From binary Galton coin-flips to six thousand colliding sand discs falling through an endless shaft, answered by discrete macramé knots that hold themselves up.",
                ExhibitIds = Filter("Quincunx", "Repose", "Sinnet"),
            },
            new()
            {
                Id = "memory-and-life",
                Title = "IV · Memory, Life & Script",
                Epigraph = "Traces that outlast what made them.",
                Description = "Cooling porcelain glazes recording their fracture chronology in 90° T-junctions, rivers cutting memory into rising rock, slime-mold arteries condensing from scent, Lenia solitons, and asemic pages at the threshold of meaning.",
                ExhibitIds = Filter("Craquelure", "Erosion", "PhysarumWorlds", "Lenia", "Almost"),
            },
            new()
            {
                Id = "geometry-and-chaos",
                Title = "V · Light, Crystal, Number & Symmetry",
                Epigraph = "Caustic cusps, snow-crystal letters, hailstone watersheds & impossible floors.",
                Description = "From refractive optical catastrophes in crown and flint glass and six-fold Nakaya snow crystals to the towering 3n+1 Collatz watershed, prime-factorization soap froths, strange attractors, and Penrose kites.",
                ExhibitIds = Filter("Caustic", "Frost", "Hailstone", "SoapBubble", "Strange", "Penrose", "Tiling"),
            },
            new()
            {
                Id = "complete-walk",
                Title = "VI · Complete Gallery Walk",
                Epigraph = "Every room in the collection, unhurried.",
                Description = "Walk the entire Kallista collection in curatorial sequence—from the wind-scoured vitrine of Leeward through asemic writing, knots, rivers, oscillators, and strange attractors.",
                ExhibitIds = available.Select(a => a.Id).ToList(),
            },
        };

        return tours.Where(t => t.ExhibitIds.Count > 0).ToList();
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "Kallista.slnx")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Directory.GetCurrentDirectory();
    }

    private static string? ExtractXmlSummaryFallback(string exhibitDir)
    {
        foreach (string cs in Directory.GetFiles(exhibitDir, "*Sketch.cs").OrderBy(f => f))
        {
            string lines = File.ReadAllText(cs);
            var matches = Regex.Matches(lines, @"^\s*///\s?(.*)$", RegexOptions.Multiline);
            if (matches.Count == 0) continue;

            var cleaned = matches
                .Select(m => Regex.Replace(m.Groups[1].Value, "</?summary>|<see cref=\"([^\"]+)\"/>", "$1").Trim())
                .Where(s => !s.StartsWith("<"))
                .ToList();
            if (cleaned.Count > 0)
                return "# Studio Note\n\n" + string.Join("\n", cleaned);
        }
        return null;
    }

    /// <summary>Draws a crisp, minimal geometric museum emblem for an exhibit card.</summary>
    public static void DrawSigil(SKCanvas c, SKRect r, SigilKind kind, SKColor accent, float phase)
    {
        float cx = r.MidX, cy = r.MidY;
        float rad = MathF.Min(r.Width, r.Height) * 0.36f;

        using var stroke = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.45f,
            Color = accent.WithAlpha(232),
        };
        using var faint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.15f,
            Color = accent.WithAlpha(118),
        };
        using var fill = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = accent.WithAlpha(42),
        };

        switch (kind)
        {
            case SigilKind.VitrineWind:
            {
                // Isometric wireframe vitrine + wind contour lines + leeward dune arc
                float w = rad * 1.15f, h = rad * 0.72f, dx = rad * 0.32f, dy = rad * 0.24f;
                var front = new SKRect(cx - w * 0.5f - dx * 0.4f, cy - h * 0.4f + dy * 0.4f, cx + w * 0.5f - dx * 0.4f, cy + h * 0.6f + dy * 0.4f);
                var back  = new SKRect(front.Left + dx, front.Top - dy, front.Right + dx, front.Bottom - dy);
                c.DrawRect(back, faint);
                c.DrawLine(front.Left, front.Top, back.Left, back.Top, faint);
                c.DrawLine(front.Right, front.Top, back.Right, back.Top, faint);
                c.DrawLine(front.Left, front.Bottom, back.Left, back.Bottom, faint);
                c.DrawLine(front.Right, front.Bottom, back.Right, back.Bottom, faint);

                for (int i = -1; i <= 1; i++)
                {
                    using var p = new SKPath();
                    float yy = cy + i * rad * 0.20f;
                    p.MoveTo(cx - rad * 0.72f, yy);
                    p.CubicTo(cx - rad * 0.15f, yy - rad * 0.16f, cx + rad * 0.20f, yy + rad * 0.16f, cx + rad * 0.72f, yy - rad * 0.04f);
                    c.DrawPath(p, stroke);
                }
                c.DrawRect(front, faint);
                break;
            }

            case SigilKind.VitrineSurf:
            {
                // Wireframe vitrine + advancing wave arcs + tiny 5-armed coral starfish!
                float w = rad * 1.25f, h = rad * 0.85f;
                c.DrawRect(new SKRect(cx - w * 0.5f, cy - h * 0.5f, cx + w * 0.5f, cy + h * 0.5f), faint);
                for (int i = 0; i < 3; i++)
                {
                    using var p = new SKPath();
                    float xWave = cx - rad * 0.35f + i * rad * 0.26f;
                    p.MoveTo(xWave, cy - h * 0.46f);
                    p.CubicTo(xWave + rad * 0.18f, cy - rad * 0.12f, xWave - rad * 0.12f, cy + rad * 0.14f, xWave + rad * 0.12f, cy + h * 0.46f);
                    stroke.Color = accent.WithAlpha((byte)(220 - i * 55));
                    c.DrawPath(p, stroke);
                }
                // Tiny 5-point sea star on the right foreshore
                using var starP = new SKPath();
                float sx = cx + rad * 0.34f, sy = cy + rad * 0.16f, sr = rad * 0.19f;
                for (int a = 0; a < 10; a++)
                {
                    float ang = a * MathF.PI / 5f - 0.3f;
                    float rr = (a % 2 == 0) ? sr : sr * 0.38f;
                    float px = sx + MathF.Cos(ang) * rr, py = sy + MathF.Sin(ang) * rr;
                    if (a == 0) starP.MoveTo(px, py); else starP.LineTo(px, py);
                }
                starP.Close();
                using var coral = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(218, 108, 74, 230) };
                c.DrawPath(starP, coral);
                break;
            }

            case SigilKind.AsemicScript:
            {
                for (int row = -1; row <= 1; row++)
                {
                    float y = cy + row * rad * 0.38f;
                    using var p = new SKPath();
                    p.MoveTo(cx - rad * 0.85f, y);
                    for (int k = 0; k < 6; k++)
                    {
                        float x0 = cx - rad * 0.85f + k * rad * 0.29f;
                        float hLoop = ((k + row * 2) % 3 == 0 ? -0.22f : 0.10f) * rad;
                        p.QuadTo(x0 + rad * 0.12f, y + hLoop, x0 + rad * 0.25f, y + ((k % 2 == 0) ? 0.04f : -0.03f) * rad);
                    }
                    c.DrawPath(p, stroke);
                }
                break;
            }

            case SigilKind.OscillatorRing:
            {
                c.DrawCircle(cx, cy, rad * 0.82f, faint);
                c.DrawCircle(cx, cy, rad * 0.44f, faint);
                for (int i = 0; i < 12; i++)
                {
                    float a = i * MathF.PI * 2f / 12f + phase * 0.3f;
                    bool locked = i < 7;
                    float rr = locked ? rad * 0.82f : rad * (0.52f + (i % 3) * 0.14f);
                    using var dot = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = locked ? accent : new SKColor(130, 134, 150, 150) };
                    c.DrawCircle(cx + MathF.Cos(a) * rr, cy + MathF.Sin(a) * rr, locked ? 2.6f : 1.8f, dot);
                }
                break;
            }

            case SigilKind.PoincareDisk:
            {
                float R = rad * 0.90f;
                c.DrawCircle(cx, cy, R, stroke);
                c.Save();
                using var clip = new SKPath();
                clip.AddCircle(cx, cy, R);
                c.ClipPath(clip, SKClipOperation.Intersect, true);
                for (int i = 0; i < 7; i++)
                {
                    float a = i * MathF.PI * 2f / 7f;
                    c.DrawCircle(cx + MathF.Cos(a) * R * 1.22f, cy + MathF.Sin(a) * R * 1.22f, R * 0.70f, faint);
                }
                c.Restore();
                break;
            }

            case SigilKind.RiverStrata:
            {
                for (int s = -2; s <= 2; s++)
                    c.DrawLine(cx - rad, cy + s * rad * 0.24f, cx + rad, cy + s * rad * 0.24f, faint);
                using var river = new SKPath();
                river.MoveTo(cx - rad * 0.15f, cy - rad * 0.85f);
                river.CubicTo(cx + rad * 0.35f, cy - rad * 0.25f, cx - rad * 0.45f, cy + rad * 0.20f, cx + rad * 0.25f, cy + rad * 0.85f);
                c.DrawPath(river, stroke);
                using var trib = new SKPath();
                trib.MoveTo(cx + rad * 0.55f, cy - rad * 0.55f);
                trib.QuadTo(cx + rad * 0.15f, cy - rad * 0.10f, cx + rad * 0.02f, cy + rad * 0.05f);
                c.DrawPath(trib, stroke);
                break;
            }

            case SigilKind.SandpileMandala:
            {
                for (int k = 0; k < 2; k++)
                {
                    c.Save();
                    c.RotateDegrees(k * 45f, cx, cy);
                    float s = rad * (k == 0 ? 0.68f : 0.52f);
                    c.DrawRect(new SKRect(cx - s, cy - s, cx + s, cy + s), k == 0 ? stroke : faint);
                    c.Restore();
                }
                c.DrawCircle(cx, cy, rad * 0.20f, stroke);
                break;
            }

            case SigilKind.MacrameKnot:
            {
                c.DrawLine(cx - rad * 0.8f, cy - rad * 0.75f, cx + rad * 0.8f, cy - rad * 0.75f, faint);
                for (int s = -1; s <= 1; s += 2)
                {
                    using var cord = new SKPath();
                    cord.MoveTo(cx + s * rad * 0.35f, cy - rad * 0.75f);
                    cord.CubicTo(cx - s * rad * 0.55f, cy - rad * 0.20f, cx + s * rad * 0.55f, cy + rad * 0.20f, cx + s * rad * 0.22f, cy + rad * 0.82f);
                    c.DrawPath(cord, stroke);
                }
                break;
            }

            case SigilKind.HailstoneArbor:
            {
                // Root pedestal ring at 1 + asymmetrical branching Collatz lightning arbor
                c.DrawOval(new SKRect(cx - rad * 0.42f, cy + rad * 0.68f, cx + rad * 0.42f, cy + rad * 0.86f), faint);
                using var trunk = new SKPath();
                trunk.MoveTo(cx, cy + rad * 0.76f);
                trunk.CubicTo(cx - rad * 0.06f, cy + rad * 0.25f, cx + rad * 0.16f, cy - rad * 0.18f, cx + rad * 0.58f, cy - rad * 0.76f);
                c.DrawPath(trunk, stroke);

                using var west = new SKPath();
                west.MoveTo(cx + rad * 0.02f, cy + rad * 0.18f);
                west.CubicTo(cx - rad * 0.34f, cy - rad * 0.06f, cx - rad * 0.52f, cy - rad * 0.38f, cx - rad * 0.64f, cy - rad * 0.72f);
                c.DrawPath(west, stroke);

                using var mid = new SKPath();
                mid.MoveTo(cx - rad * 0.32f, cy - rad * 0.18f);
                mid.QuadTo(cx - rad * 0.10f, cy - rad * 0.52f, cx - rad * 0.04f, cy - rad * 0.84f);
                c.DrawPath(mid, faint);

                using var eastTwig = new SKPath();
                eastTwig.MoveTo(cx + rad * 0.24f, cy - rad * 0.28f);
                eastTwig.QuadTo(cx + rad * 0.62f, cy - rad * 0.22f, cx + rad * 0.80f, cy - rad * 0.44f);
                c.DrawPath(eastTwig, faint);
                break;
            }

            case SigilKind.SoapFoam:
            {
                // Three 120-deg prime spokes from Origin + billowing catenary arches + central Plateau Y-junction
                c.DrawCircle(cx, cy, rad * 0.09f, stroke);
                ReadOnlySpan<float> angles = stackalloc float[] { -MathF.PI * 0.5f, MathF.PI / 6f, 5f * MathF.PI / 6f };
                Span<(float x, float y)> tips = stackalloc (float x, float y)[3];
                for (int k = 0; k < 3; k++)
                {
                    float a = angles[k];
                    float tx = cx + MathF.Cos(a) * rad * 0.78f;
                    float ty = cy + MathF.Sin(a) * rad * 0.78f;
                    tips[k] = (tx, ty);
                    c.DrawLine(cx, cy, tx, ty, faint);
                    c.DrawCircle(cx + MathF.Cos(a) * rad * 0.44f, cy + MathF.Sin(a) * rad * 0.44f, 1.8f, stroke);
                    c.DrawCircle(tx, ty, 2.2f, stroke);
                }
                for (int k = 0; k < 3; k++)
                {
                    var p0 = tips[k];
                    var p1 = tips[(k + 1) % 3];
                    float midA = angles[k] + MathF.PI / 3f;
                    using var arch = new SKPath();
                    arch.MoveTo(p0.x, p0.y);
                    arch.QuadTo(
                        cx + MathF.Cos(midA) * rad * 1.06f,
                        cy + MathF.Sin(midA) * rad * 1.06f,
                        p1.x,
                        p1.y);
                    c.DrawPath(arch, fill);
                    c.DrawPath(arch, stroke);
                }
                break;
            }

            case SigilKind.PrismCaustic:
            {
                // Equilateral prism + incoming white slit + dispersed spectral fan
                using var tri = new SKPath();
                float px = cx - rad * 0.16f;
                tri.MoveTo(px, cy - rad * 0.68f);
                tri.LineTo(px + rad * 0.62f, cy + rad * 0.46f);
                tri.LineTo(px - rad * 0.62f, cy + rad * 0.46f);
                tri.Close();
                c.DrawPath(tri, fill);
                c.DrawPath(tri, stroke);

                c.DrawLine(cx - rad * 0.92f, cy + rad * 0.16f, px - rad * 0.30f, cy - rad * 0.12f, stroke);
                c.DrawLine(px - rad * 0.30f, cy - rad * 0.12f, px + rad * 0.28f, cy - rad * 0.14f, faint);

                ReadOnlySpan<(float dy, byte rC, byte gC, byte bC)> rays = stackalloc (float, byte, byte, byte)[]
                {
                    (-0.02f, 238, 108, 96),
                    ( 0.22f, 126, 218, 154),
                    ( 0.46f, 146, 168, 248),
                };
                for (int k = 0; k < rays.Length; k++)
                {
                    var ray = rays[k];
                    using var sp = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 1.35f,
                        Color = new SKColor(ray.rC, ray.gC, ray.bC, 224),
                    };
                    c.DrawLine(px + rad * 0.28f, cy - rad * 0.14f, cx + rad * 0.92f, cy + ray.dy * rad, sp);
                }
                break;
            }

            case SigilKind.CraquelureVessel:
            {
                // Celadon dish rim + hierarchical primary crack & 90-degree gold T-junctions
                float R = rad * 0.88f;
                c.DrawCircle(cx, cy, R, fill);
                c.DrawCircle(cx, cy, R, stroke);

                using var mainCrack = new SKPath();
                mainCrack.MoveTo(cx - R * 0.86f, cy - R * 0.48f);
                mainCrack.QuadTo(cx - R * 0.08f, cy - R * 0.06f, cx + R * 0.78f, cy + R * 0.60f);
                c.DrawPath(mainCrack, stroke);

                using var goldPaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.20f,
                    Color = new SKColor(226, 174, 88, 224),
                };

                c.DrawLine(cx - R * 0.14f, cy - R * 0.10f, cx + R * 0.42f, cy - R * 0.88f, goldPaint);
                c.DrawLine(cx + R * 0.24f, cy + R * 0.18f, cx - R * 0.48f, cy + R * 0.86f, goldPaint);
                c.DrawLine(cx - R * 0.09f, cy + R * 0.42f, cx + R * 0.48f, cy + R * 0.86f, faint);
                break;
            }

            case SigilKind.FrostCrystal:
            {
                // Hexagonal prism core + six 60-degree dendritic arms with chevron side-barbs
                using var hexCore = new SKPath();
                float coreR = rad * 0.30f;
                for (int k = 0; k < 6; k++)
                {
                    float a = k * MathF.PI / 3f - MathF.PI * 0.5f;
                    float hx = cx + MathF.Cos(a) * coreR;
                    float hy = cy + MathF.Sin(a) * coreR;
                    if (k == 0) hexCore.MoveTo(hx, hy); else hexCore.LineTo(hx, hy);
                }
                hexCore.Close();
                c.DrawPath(hexCore, fill);
                c.DrawPath(hexCore, stroke);

                for (int k = 0; k < 6; k++)
                {
                    float a = k * MathF.PI / 3f - MathF.PI * 0.5f;
                    float dx = MathF.Cos(a);
                    float dy = MathF.Sin(a);
                    c.DrawLine(cx + dx * coreR, cy + dy * coreR, cx + dx * rad * 0.92f, cy + dy * rad * 0.92f, stroke);

                    float bx = cx + dx * rad * 0.58f;
                    float by = cy + dy * rad * 0.58f;
                    for (int s = -1; s <= 1; s += 2)
                    {
                        float ba = a + s * (MathF.PI / 3f);
                        c.DrawLine(bx, by, bx + MathF.Cos(ba) * rad * 0.26f, by + MathF.Sin(ba) * rad * 0.26f, faint);
                    }
                }
                break;
            }

            case SigilKind.GaltonBell:
            {
                // Pin triangle + classical Gaussian bell curve
                for (int rRow = 0; rRow < 4; rRow++)
                {
                    float py = cy - rad * 0.65f + rRow * rad * 0.22f;
                    for (int k = 0; k <= rRow; k++)
                    {
                        float px = cx + (k - rRow * 0.5f) * rad * 0.28f;
                        c.DrawCircle(px, py, 1.5f, stroke);
                    }
                }
                using var bell = new SKPath();
                bell.MoveTo(cx - rad * 0.88f, cy + rad * 0.72f);
                for (int i = 0; i <= 24; i++)
                {
                    float u = (i / 24f) * 2f - 1f;
                    float g = MathF.Exp(-u * u * 3.8f);
                    bell.LineTo(cx + u * rad * 0.88f, cy + rad * 0.72f - g * rad * 0.72f);
                }
                c.DrawPath(bell, stroke);
                break;
            }

            case SigilKind.EndlessShaft:
            {
                // Vertical shaft walls + staggered chamber baffles + falling grain column
                c.DrawLine(cx - rad * 0.68f, cy - rad * 0.86f, cx - rad * 0.68f, cy + rad * 0.86f, faint);
                c.DrawLine(cx + rad * 0.68f, cy - rad * 0.86f, cx + rad * 0.68f, cy + rad * 0.86f, faint);
                c.DrawLine(cx - rad * 0.68f, cy - rad * 0.32f, cx - rad * 0.12f, cy - rad * 0.12f, stroke);
                c.DrawLine(cx + rad * 0.68f, cy + rad * 0.12f, cx + rad * 0.10f, cy + rad * 0.30f, stroke);
                using var cone = new SKPath();
                cone.MoveTo(cx - rad * 0.58f, cy + rad * 0.80f);
                cone.LineTo(cx, cy + rad * 0.42f);
                cone.LineTo(cx + rad * 0.58f, cy + rad * 0.80f);
                cone.Close();
                c.DrawPath(cone, fill);
                c.DrawPath(cone, stroke);
                break;
            }

            case SigilKind.StrangeAttractor:
            {
                using var p = new SKPath();
                for (int i = 0; i <= 80; i++)
                {
                    float t = i * MathF.PI * 2f / 40f;
                    float x = cx + MathF.Sin(t) * rad * 0.78f;
                    float y = cy + MathF.Sin(2f * t + 0.5f) * rad * 0.48f;
                    if (i == 0) p.MoveTo(x, y); else p.LineTo(x, y);
                }
                c.DrawPath(p, stroke);
                break;
            }

            case SigilKind.PenroseStar:
            {
                for (int i = 0; i < 5; i++)
                {
                    float a = i * MathF.PI * 2f / 5f - MathF.PI * 0.5f;
                    float a2 = (i + 0.5f) * MathF.PI * 2f / 5f - MathF.PI * 0.5f;
                    using var rhomb = new SKPath();
                    rhomb.MoveTo(cx, cy);
                    rhomb.LineTo(cx + MathF.Cos(a) * rad * 0.56f, cy + MathF.Sin(a) * rad * 0.56f);
                    rhomb.LineTo(cx + MathF.Cos((a + a2) * 0.5f) * rad * 0.94f, cy + MathF.Sin((a + a2) * 0.5f) * rad * 0.94f);
                    rhomb.LineTo(cx + MathF.Cos(a2) * rad * 0.56f, cy + MathF.Sin(a2) * rad * 0.56f);
                    rhomb.Close();
                    c.DrawPath(rhomb, fill);
                    c.DrawPath(rhomb, stroke);
                }
                break;
            }

            case SigilKind.Tessellation:
            {
                // Honeycomb lattice of regular hexagons
                float hr = rad * 0.38f;
                ReadOnlySpan<(float dx, float dy)> centers = stackalloc (float, float)[]
                {
                    (0f, 0f), (0f, -1.732f * hr), (0f, 1.732f * hr),
                    (-1.5f * hr, -0.866f * hr), (1.5f * hr, -0.866f * hr),
                    (-1.5f * hr, 0.866f * hr),  (1.5f * hr, 0.866f * hr),
                };
                for (int k = 0; k < centers.Length; k++)
                {
                    using var hex = new SKPath();
                    for (int v = 0; v < 6; v++)
                    {
                        float a = v * MathF.PI / 3f;
                        float px = cx + centers[k].dx + MathF.Cos(a) * hr;
                        float py = cy + centers[k].dy + MathF.Sin(a) * hr;
                        if (v == 0) hex.MoveTo(px, py); else hex.LineTo(px, py);
                    }
                    hex.Close();
                    c.DrawPath(hex, k == 0 ? stroke : faint);
                }
                break;
            }

            case SigilKind.LeniaOrb:
            {
                c.DrawCircle(cx, cy, rad * 0.74f, fill);
                c.DrawCircle(cx, cy, rad * 0.74f, stroke);
                c.DrawCircle(cx + rad * 0.14f, cy - rad * 0.08f, rad * 0.34f, stroke);
                break;
            }

            case SigilKind.SlimeNetwork:
            {
                ReadOnlySpan<(float X, float Y)> nodes = stackalloc (float, float)[]
                {
                    (-0.65f, -0.45f), (0.05f, -0.15f), (0.72f, -0.52f),
                    (-0.45f, 0.55f),  (0.18f, 0.42f),  (0.68f, 0.35f)
                };
                int[,] edges = { {0,1}, {1,2}, {1,4}, {0,3}, {3,4}, {4,5}, {2,5} };
                for (int e = 0; e < edges.GetLength(0); e++)
                {
                    var p0 = nodes[edges[e, 0]]; var p1 = nodes[edges[e, 1]];
                    c.DrawLine(cx + p0.X * rad, cy + p0.Y * rad, cx + p1.X * rad, cy + p1.Y * rad, stroke);
                }
                break;
            }

            case SigilKind.SlimeEcosystem:
            {
                // Two rival/symbiotic spiral colonies sharing territory
                c.DrawCircle(cx - rad * 0.28f, cy - rad * 0.14f, rad * 0.48f, stroke);
                using var sec = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.45f, Color = new SKColor(218, 152, 108, 220) };
                c.DrawCircle(cx + rad * 0.28f, cy + rad * 0.16f, rad * 0.48f, sec);
                c.DrawLine(cx - rad * 0.28f, cy - rad * 0.14f, cx + rad * 0.28f, cy + rad * 0.16f, faint);
                break;
            }

            case SigilKind.FlowVortices:
            {
                // Counter-rotating Kelvin-Helmholtz vortex pair
                for (int s = -1; s <= 1; s += 2)
                {
                    float vx = cx + s * rad * 0.40f;
                    c.DrawCircle(vx, cy, rad * 0.36f, stroke);
                    c.DrawCircle(vx, cy, rad * 0.16f, faint);
                }
                c.DrawLine(cx - rad * 0.88f, cy - rad * 0.62f, cx + rad * 0.88f, cy - rad * 0.62f, faint);
                c.DrawLine(cx - rad * 0.88f, cy + rad * 0.62f, cx + rad * 0.88f, cy + rad * 0.62f, faint);
                break;
            }

            case SigilKind.PaperRibbons:
            {
                c.DrawRect(new SKRect(cx - rad * 0.72f, cy - rad * 0.72f, cx + rad * 0.72f, cy + rad * 0.72f), faint);
                for (int i = -1; i <= 1; i++)
                {
                    using var p = new SKPath();
                    float yy = cy + i * rad * 0.26f;
                    p.MoveTo(cx - rad * 0.56f, yy + rad * 0.12f);
                    p.QuadTo(cx, yy - rad * 0.24f, cx + rad * 0.56f, yy + rad * 0.06f);
                    c.DrawPath(p, stroke);
                }
                break;
            }

            default:
            {
                for (int i = -2; i <= 2; i++)
                {
                    using var p = new SKPath();
                    float y = cy + i * rad * 0.28f;
                    p.MoveTo(cx - rad * 0.85f, y);
                    p.CubicTo(cx - rad * 0.25f, y - rad * 0.32f, cx + rad * 0.25f, y + rad * 0.32f, cx + rad * 0.85f, y);
                    c.DrawPath(p, i == 0 ? stroke : faint);
                }
                break;
            }
        }
    }
}
