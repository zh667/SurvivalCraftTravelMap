using System.Diagnostics;
using System.Numerics;
using SurvivalcraftTravelMap.Map;
using SurvivalcraftTravelMap.Settings;

namespace SurvivalcraftTravelMap.UI;

/// <summary>
/// Optional capability of an <see cref="IExploredMapPixelSource"/>: exposes mutation stamps so a
/// cached rendering can invalidate only the tiles that actually changed. Sources without this
/// capability are treated as immutable after the initial fill (refreshed only on scroll/reset).
/// </summary>
internal interface IExploredMapTileVersionSource
{
    long MutationVersion { get; }

    long GetTileMutationVersion(int tileX, int tileZ);
}

/// <summary>
/// Tunables for <see cref="MiniMapTerrainTextureModel"/>. The mini map and the large map share the
/// cache but not its sizing: the mini map is small, rotates and must stay cheap every frame, while
/// the large map is full screen, never rotates and is allowed a much bigger buffer because it only
/// pays for it while the dialog is open.
/// </summary>
internal sealed record MiniMapTerrainTextureOptions
{
    /// <summary>
    /// The mini map: zoomed in to two pixels a block (its closest, 0.5), a block is drawn 2 texels
    /// across with its corners, outlines and shadow edges, within the same 512 buffer.
    /// </summary>
    public static MiniMapTerrainTextureOptions MiniMap { get; } = new()
    {
        DetailTexelsPerBlock = 2,
    };

    /// <summary>
    /// The mini map as drawn: <see cref="MiniMap"/> with its texels sized by the screen
    /// (<see cref="MatchScreenPixels"/>), within about 4 MB.
    /// </summary>
    public static MiniMapTerrainTextureOptions MiniMapOnScreen { get; } = ForMiniMapOnScreen(OperatingSystem.IsAndroid());

    /// <summary>
    /// <see cref="MiniMapOnScreen"/> for a phone or a computer. Zoomed out it shows painted tiles
    /// (<see cref="PaintedTileBudgetBytes"/>), and painting a tile the first time costs a millisecond
    /// or two, so the fill runs off the render thread, as the large map's does.
    /// </summary>
    public static MiniMapTerrainTextureOptions ForMiniMapOnScreen(bool phone) => MiniMap with
    {
        MatchScreenPixels = true,
        MaxTexelCount = 1_024 * 1_024,
        MaxScreenPixelsPerTexel = ScreenPixelsPerTexelCap(phone),
        PaintedTileBudgetBytes = phone ? 4L << 20 : 8L << 20,
        FillsInBackground = true,
        RefillTimeBudgetSeconds = 0.004,
        ResetRefillTimeBudgetSeconds = 0.008,
    };

    /// <summary>
    /// The most screen pixels one texel may cover on a computer: one, as Diorama picks its level
    /// (at least a texel a screen pixel), so the map is never magnified while zoomed out and the
    /// mipmaps (<see cref="TextureMips"/>) blend one texel size into the next without a jump. It
    /// was 1.41: a texel switching from 0.7 to 1.41 screen pixels went from sharp to soft, and the
    /// map's contrast with it by up to 45% (isolated lab, 2026-12-08). Past the texel budget (a
    /// large screen at the standard tier) the cap grows, as ever.
    /// </summary>
    public const float ComputerMaxScreenPixelsPerTexel = 1f;

    /// <summary>
    /// The same on a phone: about half the texels, and so half the memory (the buffer is kept twice
    /// on the CPU and once on the GPU), for a texel no wider than two of its dense screen's pixels
    /// (the user, 2026-12-07).
    /// </summary>
    public const float PhoneMaxScreenPixelsPerTexel = 2f;

    public static float ScreenPixelsPerTexelCap(bool phone) =>
        ScreenPixelsPerTexelCapOverride ?? (phone ? PhoneMaxScreenPixelsPerTexel : ComputerMaxScreenPixelsPerTexel);

    /// <summary>Set by the isolated lab (by reflection) to compare caps; null in the game.</summary>
    internal static float? ScreenPixelsPerTexelCapOverride { get; set; }

    /// <summary>
    /// Sizing for the full-screen large map. The buffer is deliberately much larger than the mini
    /// map's: at the default zoom the Standard tier lands on roughly one texel per screen pixel,
    /// which is the point of the exercise.
    /// <para>
    /// The refill is paced by a wall-clock budget, not by the texel cost model. The cost model is
    /// calibrated for cold tiles (a tile's snapshot and its region-sum table have to be faulted in),
    /// which is right the first time the map opens and wildly pessimistic afterwards: a zoom
    /// re-reads tiles that are already resident, where the same "budget" buys about thirty times
    /// the work. Pacing by measured time spends whatever the device can afford per frame, so a zoom
    /// resharpens in a few frames instead of a few seconds, and a slow phone still gets a bounded
    /// frame. The texel budgets stay on as a ceiling for the cold case.
    /// </para>
    /// </summary>
    public static MiniMapTerrainTextureOptions ForLargeMap(LargeMapDetail detail) =>
        ForLargeMap(detail, OperatingSystem.IsAndroid());

    /// <summary><see cref="ForLargeMap(LargeMapDetail)"/> for a phone or a computer.</summary>
    public static MiniMapTerrainTextureOptions ForLargeMap(LargeMapDetail detail, bool phone)
    {
        // The texel budget is what each tier may hold (4 bytes a texel, kept twice on the CPU and
        // once on the GPU): enough for texels no bigger than 1.41 screen pixels on a 1080p screen
        // at the standard tier, a 1440p one at high; past it the texels grow instead.
        var (maxTextureSize, detailTextureSize, refillBudget, refillSeconds, uploadInterval, texelCount) = detail switch
        {
            LargeMapDetail.PowerSaver => (512, 1_024, 32_768, 0.003, 0.1, 1_200_000),
            LargeMapDetail.High => (2_048, 2_048, 98_304, 0.006, 0.25, 9_000_000),
            _ => (1_024, 2_048, 65_536, 0.005, 0.15, 5_200_000),
        };

        return new MiniMapTerrainTextureOptions
        {
            MaxTextureSize = maxTextureSize,
            MatchScreenPixels = true,
            MaxTexelCount = texelCount,
            MaxScreenPixelsPerTexel = ScreenPixelsPerTexelCap(phone),

            // Zoomed in far enough, a block is drawn several texels across with its corners,
            // outlines and shadow edges (MapDetailPainter) — which takes a bigger buffer for the
            // same view, so the detailed buffer may grow past the plain one.
            DetailTexelsPerBlock = MiniMapTerrainTextureModel.MaxDetailTexelsPerBlock,
            DetailMaxTextureSize = detailTextureSize,

            // The detail is whole at every zoom (no fade-in): zoomed out, a texel shows the
            // detailed picture averaged (painted tiles), so zooming in only sharpens what was
            // already there, rather than bringing corners and outlines in (2026-12-08; they faded
            // in from 2.5 to 5 screen pixels a block before, the user's 2026-12-07 request).
            PaintedTileBudgetBytes = (detail, phone) switch
            {
                (LargeMapDetail.PowerSaver, _) => 8L << 20,
                (LargeMapDetail.High, false) => 64L << 20,
                (_, true) => 12L << 20,
                _ => 32L << 20,
            },
            RefillTexelBudgetPerFrame = refillBudget,
            ResetRefillTexelBudget = refillBudget * 2,
            RefillTimeBudgetSeconds = refillSeconds,
            ResetRefillTimeBudgetSeconds = refillSeconds * 2,

            // ...and better still, off the render thread entirely. Map tile snapshots are
            // immutable and their region-sum tables are published through a thread-safe Lazy, so
            // the fill is a pure reader; the frame then costs only the upload.
            FillsInBackground = true,

            // The large map never rotates, so the domain only has to span the longer viewport
            // edge, and panning is deliberate rather than continuous — both let the margin shrink
            // well below the mini map's, which is worth a whole texture-size step of sharpness.
            CoversRotatingViewport = false,
            DomainMarginFactor = 1.05f,
            UseCoarsePrepass = true,

            // Pinch zoom is continuous, so a single gesture sweeps through several texel sizes.
            // Rebuilding at each one costs a resample and restarts the refill. Short enough that a
            // gesture that has stopped resharpens straight away; long enough that one that has not
            // does its sweeping against a single buffer.
            ResolutionSettleSeconds = 0.05,

            // Uploads replace the whole texture level (the engine has no sub-rectangle upload), so
            // the bigger the buffer the less often it may be pushed. This only bites while a fill
            // is in flight — a settled map uploads nothing at all.
            UploadMinIntervalSeconds = uploadInterval,
            VersionPollIntervalSeconds = 0.5,
        };
    }

    /// <summary>
    /// Memory for map tiles painted once and halved for zooming out (<see cref="PaintedTileCache"/>):
    /// with it, a texel of a block or more is that size's average of the detailed picture, so every
    /// zoom shows the same picture. 0 paints each texel from averaged heights and colours instead.
    /// </summary>
    public long PaintedTileBudgetBytes { get; init; }

    /// <summary>Upper bound for the square buffer's side, in texels. Powers of two only.</summary>
    public int MaxTextureSize { get; init; } = MiniMapTerrainTextureModel.MaxTextureSize;

    /// <summary>
    /// Texels per block the buffer may go up to in the light-and-shade look (1, 2 or 4): above 1, a
    /// block is drawn with its corner shading, outlines and shadow edges once the zoom allows.
    /// </summary>
    public int DetailTexelsPerBlock { get; init; } = 1;

    /// <summary>Upper bound for the buffer's side while it holds more than one texel per block; 0 for <see cref="MaxTextureSize"/>.</summary>
    public int DetailMaxTextureSize { get; init; }

    /// <summary>
    /// Zoom (blocks per pixel) at which the detail starts to show, and where it is whole: between
    /// them corner shading, outlines and shadow edges fade in. Equal (the default) for no fade.
    /// </summary>
    public float DetailFadeStartBlocksPerPixel { get; init; } = 0.5f;

    public float DetailFullBlocksPerPixel { get; init; } = 0.5f;

    public int RefillTexelBudgetPerFrame { get; init; } =
        MiniMapTerrainTextureModel.RefillTexelBudgetPerFrame;

    /// <summary>
    /// Sizes the buffer by the screen, as the reference map (Diorama) picks its tile levels: a
    /// texel is never more than <see cref="MaxScreenPixelsPerTexel"/> screen pixels across (so the
    /// map does not turn blocky at some zooms and sharp at others), and the buffer is a rectangle
    /// of whole cells fitted to the viewport rather than a power-of-two square. The size then
    /// depends only on the viewport, so zooming never resizes it; only the texel size steps.
    /// <see cref="MaxTextureSize"/> and <see cref="DetailMaxTextureSize"/> no longer apply,
    /// <see cref="MaxTexelCount"/> does, and the detail fade reads blocks per screen pixel.
    /// </summary>
    public bool MatchScreenPixels { get; init; }

    /// <summary>With <see cref="MatchScreenPixels"/>: the largest a texel may show, in screen pixels.</summary>
    public float MaxScreenPixelsPerTexel { get; init; } = ComputerMaxScreenPixelsPerTexel;

    /// <summary>
    /// With <see cref="MatchScreenPixels"/>: most texels the buffer may hold; a viewport that would
    /// need more gets bigger texels instead.
    /// </summary>
    public int MaxTexelCount { get; init; } = 1_024 * 1_024;

    public int ResetRefillTexelBudget { get; init; } =
        MiniMapTerrainTextureModel.ResetRefillTexelBudget;

    /// <summary>
    /// Wall-clock ceiling for one frame's refill, alongside the texel ceiling — whichever runs out
    /// first ends the frame's work, and a cell already started always finishes. Zero leaves the
    /// texel cost model solely in charge, which is what the mini map wants (its texel ceiling is
    /// well under a millisecond of work, so a clock would never bind) and what keeps the fill
    /// deterministic under test.
    /// </summary>
    public double RefillTimeBudgetSeconds { get; init; }

    public double ResetRefillTimeBudgetSeconds { get; init; }

    public float DomainMarginFactor { get; init; } = MiniMapTerrainTextureModel.DomainMarginFactor;

    public double UploadMinIntervalSeconds { get; init; } =
        MiniMapTerrainTextureModel.UploadMinIntervalSeconds;

    public double VersionPollIntervalSeconds { get; init; } =
        MiniMapTerrainTextureModel.VersionPollIntervalSeconds;

    /// <summary>
    /// How long a newly requested resolution has to stay requested before the buffer is rebuilt for
    /// it — but only while the current buffer still covers the viewport, so this can never delay
    /// the growth a zoom-out needs. Zero rebuilds on the frame the request appears, which is right
    /// for the mini map (its zoom moves in discrete setting steps) and wrong for a pinch.
    /// </summary>
    public double ResolutionSettleSeconds { get; init; }

    /// <summary>
    /// Ceiling on the map tiles a single version poll may stamp. Guards the zoomed-out large map,
    /// where one cell can cover thousands of tiles.
    /// </summary>
    public long MaxVersionScanTilesPerPoll { get; init; } = 65_536;

    /// <summary>
    /// True when the viewport may rotate under the buffer, which forces the domain to cover the
    /// viewport's circumscribed circle. The large map never rotates, so it covers only the longer
    /// viewport edge — worth roughly a factor of 1.4 in span, i.e. a whole texture-size step.
    /// </summary>
    public bool CoversRotatingViewport { get; init; } = true;

    /// <summary>
    /// True to run the refill on a worker thread, leaving the render thread with nothing but the
    /// upload. Worth it for the large map, whose fill is big enough to be felt in the frame; the
    /// mini map's is a fraction of a millisecond and not worth a thread hand-off.
    /// </summary>
    public bool FillsInBackground { get; init; }

    /// <summary>
    /// True to paint every cell once at <see cref="MiniMapTerrainTextureModel.CoarseFactor"/>
    /// granularity (point samples, no region averaging) before refining it to full detail. Costs
    /// about 2% extra work overall but puts a complete — if blocky — map on screen within a few
    /// frames instead of after the seconds a full-detail fill of a large buffer takes.
    /// </summary>
    public bool UseCoarsePrepass { get; init; }
}

/// <summary>
/// CPU model behind the mini map terrain texture cache. Maintains a world-aligned square pixel
/// buffer (1 texel = <see cref="TexelBlocks"/> blocks, power of two) that covers the rotating mini
/// map viewport with scroll margin, refills only cells whose tiles mutated (budgeted per frame,
/// nearest-to-player first), and throttles GPU uploads. The widget draws the whole buffer as a
/// single textured quad per frame instead of thousands of per-cell quads, which is what makes the
/// mini map cheap: staleness only delays *content*, never the quad's world anchoring, because the
/// buffer is world-aligned.
/// </summary>
internal sealed class MiniMapTerrainTextureModel
{
    public const int MaxTextureSize = 512;
    public const int MinTextureSize = 128;

    /// <summary>Most texels a block may be drawn across; texel sizes run from 1/4 block to a tile.</summary>
    public const int MaxDetailTexelsPerBlock = 4;
    private const int MinTexelShift = -2;
    private const int MaxTexelShift = 6;
    /// <summary>
    /// Largest refill unit, in texels per side. The unit shrinks as a texel grows (see
    /// <see cref="ChooseCellTexels"/>) so that one unit of work stays bounded.
    /// </summary>
    public const int CellTexels = 64;

    /// <summary>Smallest refill unit, in texels per side. Must be a multiple of CoarseFactor.</summary>
    public const int MinCellTexels = 8;

    // Xaero's minimap caps per-frame map writes at ~100 16x16 tiles (~25k pixels, roughly 8% of a
    // 60fps frame). Use the same scale for steady-state refills; allow a larger burst right after
    // a reset (zoom/setting change) so the map reappears within a few frames.
    public const int RefillTexelBudgetPerFrame = 24_576;
    public const int ResetRefillTexelBudget = 65_536;

    public const float DomainMarginFactor = 1.3f;
    public const double VersionPollIntervalSeconds = 0.15;
    public const double UploadMinIntervalSeconds = 0.15;

    /// <summary>
    /// Side of the texel square a single coarse-pass sample is replicated across. Must divide
    /// <see cref="CellTexels"/>.
    /// </summary>
    public const int CoarseFactor = 8;

    private readonly MiniMapTerrainTextureOptions _options;
    private Rgba32[] _pixels = [];
    private Rgba32[] _scratchPixels = [];
    private long[] _cellVersions = [];
    private long[] _scratchCellVersions = [];
    private CellDetail[] _cellDetails = [];
    private CellDetail[] _scratchCellDetails = [];
    private int[] _cellRefillOrder = [];
    private float _cellOrderAspect = float.NaN;
    private int _cellOrderCellsX;
    // The buffer is _textureSize texels across (world X) and _textureHeight down (world Z).
    private int _textureSize;
    private int _textureHeight;
    private int _cellTexels = CellTexels;
    // A texel is 2^shift blocks: 1/4 block at -2 up to a whole tile at 6.
    private int _texelShift;
    private int _pendingTextureSize;
    private int _pendingTextureHeight;
    private int _pendingTexelShift;
    private double _pendingResolutionTime;
    private long _originX;
    private long _originZ;
    private float _bakedShadingStrength = float.NaN;
    private long _lastSeenMutationVersion = long.MinValue;
    private double _lastVersionPollTime = double.NegativeInfinity;
    private double _lastUploadTime = double.NegativeInfinity;
    private bool _uploadPending;
    private bool _forceNextUpload;
    private Task? _fillTask;
    private bool _rebuildInFlight;
    private bool _backgroundFillBroken;
    private bool _contentInvalidationRequested;
    private bool _repaintRequested;
    private MapSeason _season;

    // The season a fill batch paints with. Written on the render thread only while no batch is in
    // flight, so a background batch always sees one consistent value.
    private MapSeason _fillSeason;
    private float _fillDetail = 1f;

    // The sun far-out fills light slopes by (null: the recorded light), and the one painted with.
    private MapLight? _fillLight;
    private int _paintedLightKey = int.MinValue;

    /// <summary>Texel shift past which the live light layer is not worked out (2 blocks a texel).</summary>
    private const int LiveLightShiftReach = 1;
    private float[] _fillHeights = [];
    private MapTerrainPixel[] _fillPixels = [];
    private bool[] _fillFound = [];

    // The look the painted cells were painted for, and the paint fills use.
    private MapLook _paintedLook = MapLook.Flat;
    private MapPaint _fillPaint = MapPaint.FlatDay(1f);
    private Rgba32[] _presentedPixels = [];
    private int _presentedTextureSize;
    private int _presentedTextureHeight;
    private int _presentedTexelShift;
    private MapDetailPainter? _detailPainter;
    private PaintedTileCache? _paintedTiles;
    private IExploredMapPixelSource? _paintedSource;
    private IExploredMapTileVersionSource? _fillVersionSource;
    private int _patternVersion = MapTopPatterns.Version;
    private long _presentedOriginX;
    private long _presentedOriginZ;

    public MiniMapTerrainTextureModel()
        : this(MiniMapTerrainTextureOptions.MiniMap)
    {
    }

    public MiniMapTerrainTextureModel(MiniMapTerrainTextureOptions options) =>
        _options = options ?? throw new ArgumentNullException(nameof(options));

    private enum CellDetail : byte
    {
        /// <summary>Nothing painted yet; the cell's texels are transparent.</summary>
        Empty,

        /// <summary>Painted, but either at coarse granularity or from stale tile data.</summary>
        Provisional,

        /// <summary>Painted at full detail from current tile data.</summary>
        Complete,
    }

    public MiniMapTerrainTextureOptions Options => _options;

    /// <summary>
    /// Tick source the per-frame refill clock is measured against. Tests replace it with a frozen
    /// one so the fill is paced solely by the deterministic texel cost model.
    /// </summary>
    internal Func<long> RefillTimestampProvider { get; set; } = Stopwatch.GetTimestamp;

    /// <summary>
    /// How a background refill batch is dispatched. Tests substitute an inline scheduler, which
    /// makes the model behave exactly as it does with <c>FillsInBackground</c> off.
    /// </summary>
    internal Func<Action, Task> FillScheduler { get; set; } = static work => Task.Run(work);

    /// <summary>
    /// Wall clock one background batch may run for. Larger than the inline budgets because there
    /// is no frame to protect out there — only the batch's own latency, which decides how quickly
    /// the map resharpens.
    /// </summary>
    private const double BackgroundBatchSeconds = 0.015;

    // What the caller draws. It lags the working state while a rebuild is in flight: the buffer,
    // its world anchoring and the texture size have to change together or the terrain would be
    // drawn at the wrong scale for the frames in between, so the previous buffer stays on screen —
    // correctly anchored, at its old sharpness — until the new one is finished and published.
    public int TextureSize => _presentedTextureSize;

    /// <summary>Texels down (world Z); equal to <see cref="TextureSize"/> unless sized by the screen.</summary>
    public int TextureHeight => _presentedTextureHeight;

    /// <summary>
    /// Screen pixels per map-surface unit (the widget's scale on screen), for
    /// <see cref="MiniMapTerrainTextureOptions.MatchScreenPixels"/>. Set by the widget each frame.
    /// </summary>
    public float ScreenPixelsPerUnit { get; set; } = 1f;

    /// <summary>
    /// Whether the texture wants its mipmaps (<see cref="TextureMips"/>): only when a texel may be
    /// smaller than a screen pixel. At the phone's cap of two a texel is always one to two screen
    /// pixels across, so the GPU would never read past level 0 and building and uploading the
    /// chain would only cost (some 5 ms of the CPU's and a third more upload a time; measured on
    /// the phone, 2026-12-09).
    /// </summary>
    public bool WantsMipmaps => _options.MaxScreenPixelsPerTexel < 2f;

    /// <summary>Screen pixels one presented texel spans at this zoom.</summary>
    public float ScreenPixelsPerTexel(float blocksPerPixel) =>
        TexelSize(_presentedTexelShift) * MathF.Max(ScreenPixelsPerUnit, 1e-3f) / MathF.Max(blocksPerPixel, 1e-6f);

    /// <summary>Blocks per texel, at least 1; see <see cref="TexelsPerBlock"/> for texels smaller than a block.</summary>
    public int TexelBlocks => _presentedTexelShift >= 0 ? 1 << _presentedTexelShift : 1;

    /// <summary>Texels per block, at least 1.</summary>
    public int TexelsPerBlock => _presentedTexelShift < 0 ? 1 << -_presentedTexelShift : 1;

    public long OriginX => _presentedOriginX;

    public long OriginZ => _presentedOriginZ;

    public long SpanBlocks => ToBlocks(_presentedTextureSize, _presentedTexelShift);

    /// <summary>Blocks the presented buffer spans along world Z.</summary>
    public long SpanBlocksZ => ToBlocks(_presentedTextureHeight, _presentedTexelShift);

    /// <summary>Span of the buffer being worked on, which is what the domain maths reasons about.</summary>
    private long WorkingSpanBlocks => ToBlocks(_textureSize, _texelShift);

    private long WorkingSpanBlocksZ => ToBlocks(_textureHeight, _texelShift);

    private static long ToBlocks(long texels, int shift) => shift >= 0 ? texels << shift : texels >> -shift;

    private static long ToTexels(long blocks, int shift) => shift >= 0 ? blocks >> shift : blocks << -shift;

    private static float TexelSize(int shift) => shift >= 0 ? 1 << shift : 1f / (1 << -shift);

    public Rgba32[] Pixels => _presentedPixels;

    // Counted with a plain loop rather than LINQ: a settled map still asks every frame whether it
    // has work, and at the High tier that is 4096 cells to look at.
    internal int DirtyCellCount => CountCells(CellDetail.Complete, equal: false);

    /// <summary>Cells that have nothing painted at all — nothing to show, not merely stale.</summary>
    internal int EmptyCellCount => CountCells(CellDetail.Empty, equal: true);

    private int CountCells(CellDetail detail, bool equal)
    {
        var cells = _cellDetails;
        var count = 0;
        for (var index = 0; index < cells.Length; index++)
        {
            if ((cells[index] == detail) == equal)
            {
                count++;
            }
        }

        return count;
    }

    private const long UnfilledVersion = long.MinValue;

    internal int CellTexelsPerSide => _cellTexels;

    private int CellsX => _textureSize / _cellTexels;

    private int CellsZ => _textureHeight / _cellTexels;

    private long CellBlocks => ToBlocks(_cellTexels, _texelShift);

    /// <summary>
    /// Refill work is charged per texel, but its real cost is dominated by the map tiles a cell
    /// faults in — and a cell covers texelBlocks^2 tiles, so at a zoomed-out texel size a single
    /// 64-texel cell can touch thousands of them and blow a whole frame. Shrink the cell as the
    /// texel grows to keep one unit of work at a couple of tiles, subject to a cell still covering
    /// whole tiles (the version stamp and the aggregate reads both depend on that).
    /// </summary>
    /// <summary>Map tiles one cell covers. Cells always cover whole tiles.</summary>
    internal int TilesPerCell
    {
        get
        {
            var tilesPerSide = Math.Max(1, (int)(CellBlocks / MapTile.Size));
            return tilesPerSide * tilesPerSide;
        }
    }

    private void EnsureScratchPixels(int pixelCount)
    {
        if (_scratchPixels.Length != pixelCount)
        {
            _scratchPixels = new Rgba32[pixelCount];
        }
    }

    private static int ChooseCellTexels(int texelShift)
    {
        const int targetCellBlocks = 2 * MapTile.Size;
        var cellTexels = CellTexels;
        while (cellTexels > MinCellTexels && ToBlocks(cellTexels, texelShift) > targetCellBlocks)
        {
            cellTexels >>= 1;
        }

        return cellTexels;
    }

    /// <summary>
    /// Advances the cache one frame. Returns true when the caller must upload
    /// <see cref="Pixels"/> to the GPU texture now.
    /// </summary>
    public bool Update(
        IExploredMapPixelSource source,
        MapTransform transform,
        float heightShadingStrength,
        double time)
    {
        ArgumentNullException.ThrowIfNull(source);

        // A background batch owns the working buffers for as long as it runs, so the frame does
        // nothing at all until it is done — including not reporting an upload, which would read
        // the buffer out from under it. Drawing carries on from the presented state, which the
        // batch never touches.
        if (!TryCollectBackgroundFill())
        {
            return false;
        }

        // Painted tiles belong to the source they were read from (the surface, the caves, a world):
        // tile versions of another source say nothing about them.
        if (!ReferenceEquals(source, _paintedSource))
        {
            _paintedSource = source;
            _paintedTiles?.Clear();
        }

        // Colours depend on the season (snow and ice come and go with it), so a season step
        // repaints what is painted — keeping it on screen until each cell is redone, the same way
        // a changed tile is refreshed. No tile is re-read from disk for this beyond what the
        // ordinary budgeted refill does.
        var season = SeasonSource();
        if (season != _season)
        {
            _season = season;
            MarkPaintedCellsForRepaint();
        }

        _fillSeason = _season;

        // Zoomed out past the live light's reach (see TravelMapRenderModel.LiveLightMaximumStride),
        // slopes are lit by the sun of the moment from the texels' average heights (FillCell), and
        // repainted when it moves a step. Closer in, the live light layer's tile versions do that.
        var liveLight = LiveSun.Current;
        _fillLight = Painter == MapShading.Paint
            && liveLight.Live
            && source is ILiveLitMapSource { IsLiveLit: true }
                ? liveLight
                : null;
        var lightKey = _fillLight?.Key ?? int.MinValue;
        if (lightKey != _paintedLightKey)
        {
            _paintedLightKey = lightKey;
            if (_texelShift > LiveLightShiftReach)
            {
                MarkPaintedCellsForRepaint();
            }
        }

        // Switching between the flat and the oblique layout moves every texel: start over.
        var oblique = ObliqueSource();
        if (oblique != _oblique)
        {
            _oblique = oblique;
            InvalidateContent();
            ApplyRequestedContentInvalidation();
        }

        // So does new texture grain (the patterns arrive once the world's textures are read).
        var patterns = MapTopPatterns.Version;
        if (patterns != _patternVersion)
        {
            _patternVersion = patterns;
            MarkPaintedCellsForRepaint();
        }

        // A change of look repaints the same way. The night does not: it is a per-frame tint.
        var look = LookSource();
        if (look != _paintedLook)
        {
            _paintedLook = look;
            MarkPaintedCellsForRepaint();
        }

        _fillPaint = MapPaint.For(look, 0f, 1f, tintPerFrame: true);

        var viewport = transform.ViewportSize;
        if (!float.IsFinite(viewport.X)
            || !float.IsFinite(viewport.Y)
            || viewport.X <= 0f
            || viewport.Y <= 0f
            || !float.IsFinite(transform.BlocksPerPixel)
            || transform.BlocksPerPixel <= 0f
            || !float.IsFinite(transform.Center.X)
            || !float.IsFinite(transform.Center.Y))
        {
            return false;
        }

        var (extentX, extentZ) = ViewportExtents(viewport);
        var neededSpanX = extentX * transform.BlocksPerPixel * _options.DomainMarginFactor;
        var neededSpanZ = extentZ * transform.BlocksPerPixel * _options.DomainMarginFactor;
        // Detail only where it is drawn — the light-and-shade look, from above or oblique — and no
        // finer than the screen shows it. The detailed fill paints the terrain (MapDetailPainter),
        // so layers painted otherwise (the night glow) never take it.
        var detailed = look is MapLook.Shaded or MapLook.Oblique && Painter == MapShading.Paint;
        int texelShift, textureSize, textureHeight;
        float detailAmount;
        if (_options.MatchScreenPixels)
        {
            // Measured on the screen: a block gets texels by how many screen pixels it spans.
            var blocksPerScreenPixel = transform.BlocksPerPixel / MathF.Max(ScreenPixelsPerUnit, 1e-3f);
            (texelShift, textureSize, textureHeight) = ChooseScreenResolution(
                extentX * ScreenPixelsPerUnit,
                extentZ * ScreenPixelsPerUnit,
                blocksPerScreenPixel,
                detailed ? _options.DetailTexelsPerBlock : 1);
            detailAmount = texelShift < 0 ? DetailAmount(blocksPerScreenPixel) : _fillDetail;
        }
        else
        {
            var detail = detailed
                ? Math.Min(_options.DetailTexelsPerBlock, (int)MathF.Floor(1f / transform.BlocksPerPixel))
                : 1;
            (texelShift, textureSize) = ChooseResolution(MathF.Max(neededSpanX, neededSpanZ), detail);
            textureHeight = textureSize;

            // How much of that detail shows: it comes in over the options' fade, in quarter steps
            // (each step repaints in the background, keeping the picture on screen meanwhile).
            detailAmount = detail >= 2 ? DetailAmount(transform.BlocksPerPixel) : _fillDetail;
        }
        if (detailAmount != _fillDetail)
        {
            _fillDetail = detailAmount;
            MarkPaintedCellsForRepaint();
        }
        var versionSource = source as IExploredMapTileVersionSource;

        // A resolution change is urgent only when the current domain has stopped covering the
        // viewport (zooming out). Refinements (zooming in) can wait for the gesture to settle,
        // which keeps a pinch from rebuilding the buffer at every texel size it sweeps through.
        var rebake = heightShadingStrength != _bakedShadingStrength;
        var wantsResolution = textureSize != _textureSize
            || textureHeight != _textureHeight
            || texelShift != _texelShift;
        var settled = wantsResolution && HasResolutionSettled(textureSize, textureHeight, texelShift, time);
        if (!wantsResolution)
        {
            _pendingTextureSize = 0;
            _pendingTextureHeight = 0;
            _pendingTexelShift = 0;
        }

        var reset = _textureSize <= 0
            || rebake
            || (wantsResolution
                && (settled
                    || DomainCapacity(_textureSize, _texelShift) < neededSpanX
                    || DomainCapacity(_textureHeight, _texelShift) < neededSpanZ));
        if (reset)
        {
            // Rebuilding means allocating and resampling a whole buffer — several milliseconds at
            // the larger tiers, and the one thing left that a zoom could be felt through. Whenever
            // there is a published buffer to keep drawing, hand the entire rebuild to the worker
            // and publish it only once it is ready; the map holds its previous sharpness until
            // then, exactly as the in-place resample used to look, at no cost to the frame.
            if (_presentedTextureSize > 0
                && _options.FillsInBackground
                && !_backgroundFillBroken)
            {
                StartRebuild(
                    source,
                    versionSource,
                    textureSize,
                    textureHeight,
                    texelShift,
                    heightShadingStrength,
                    transform.Center,
                    ViewportAspect(viewport),
                    carryOverContent: !rebake,
                    reset ? _options.ResetRefillTexelBudget : _options.RefillTexelBudgetPerFrame);
                return _rebuildInFlight ? false : ConsumeUploadRequest(time);
            }

            // The old buffer is resampled into the new one unless its colours are known to be
            // wrong, so a zoom step never blanks the map: it keeps whatever was on screen and
            // sharpens it in place.
            var carried = Reset(
                textureSize,
                textureHeight,
                texelShift,
                heightShadingStrength,
                transform.Center,
                ViewportAspect(viewport),
                carryOverContent: !rebake);
            Publish(requestUpload: carried);
        }
        else if (RequiresRecenter(transform))
        {
            Scroll(transform.Center);
            Publish(requestUpload: true);
        }
        else
        {
            PollVersions(versionSource, time);
        }

        var texelBudget = reset
            ? _options.ResetRefillTexelBudget
            : _options.RefillTexelBudgetPerFrame;
        if (_options.FillsInBackground && !_backgroundFillBroken)
        {
            // A due upload takes the frame to itself: handing the batch off first would have the
            // worker rewriting texels while the caller is pushing the buffer to the GPU. The batch
            // starts on the next frame instead, which costs nothing — uploads are throttled to one
            // every several frames anyway.
            if (ConsumeUploadRequest(time))
            {
                return true;
            }

            if (DirtyCellCount > 0)
            {
                StartBackgroundFill(source, versionSource, texelBudget);
                if (_fillTask is not null)
                {
                    return false;
                }

                // An inline batch (tests) has already finished and may have queued an upload.
                return ConsumeUploadRequest(time);
            }

            return false;
        }

        RefillDirtyCells(
            source,
            versionSource,
            texelBudget,
            reset ? _options.ResetRefillTimeBudgetSeconds : _options.RefillTimeBudgetSeconds);
        return ConsumeUploadRequest(time);
    }

    /// <summary>
    /// Returns false while a background batch still owns the buffers. Also folds in a finished
    /// batch: a batch that faulted retires background filling for good and falls back to filling
    /// inline, because a half-painted map beats one that has silently stopped updating.
    /// </summary>
    private bool TryCollectBackgroundFill()
    {
        if (_fillTask is not { } running)
        {
            ApplyRequestedContentInvalidation();
            return true;
        }

        if (!running.IsCompleted)
        {
            return false;
        }

        _fillTask = null;
        if (running.Exception is { } fault)
        {
            _backgroundFillBroken = true;
            ReportBackgroundFillFailure(fault);
        }

        if (_rebuildInFlight)
        {
            _rebuildInFlight = false;
            Publish(requestUpload: true);
        }

        ApplyRequestedContentInvalidation();
        return true;
    }

    /// <summary>
    /// Makes the working buffer the one the caller draws. Called on the render thread only, and
    /// only when no batch is in flight, so the swap is never observed half-done.
    /// </summary>
    /// <param name="requestUpload">
    /// False when the buffer being published has nothing on it yet: claiming an upload would spend
    /// the frame pushing a blank texture and cost the first fill batch a frame for nothing.
    /// </param>
    private void Publish(bool requestUpload)
    {
        _presentedPixels = _pixels;
        _presentedTextureSize = _textureSize;
        _presentedTextureHeight = _textureHeight;
        _presentedTexelShift = _texelShift;
        _presentedOriginX = _originX;
        _presentedOriginZ = _originZ;
        if (requestUpload)
        {
            _uploadPending = true;
            _forceNextUpload = true;
        }
    }

    /// <summary>
    /// Runs a whole resolution change — allocate, resample from the published buffer, and the
    /// first refill batch — off the render thread. The published state is left alone until it
    /// completes, so the map keeps drawing at its previous resolution in the meantime.
    /// </summary>
    private void StartRebuild(
        IExploredMapPixelSource source,
        IExploredMapTileVersionSource? versionSource,
        int textureSize,
        int textureHeight,
        int texelShift,
        float shadingStrength,
        Vector2 center,
        float viewportAspect,
        bool carryOverContent,
        int texelBudget)
    {
        var task = FillScheduler(() =>
        {
            Reset(textureSize, textureHeight, texelShift, shadingStrength, center, viewportAspect, carryOverContent);
            RefillDirtyCells(source, versionSource, texelBudget, BackgroundBatchSeconds);
        });

        if (task.IsCompleted)
        {
            _fillTask = null;
            _rebuildInFlight = false;
            if (task.Exception is { } inlineFault)
            {
                _backgroundFillBroken = true;
                ReportBackgroundFillFailure(inlineFault);
            }

            Publish(requestUpload: true);
            return;
        }

        _fillTask = task;
        _rebuildInFlight = true;
    }

    private void StartBackgroundFill(
        IExploredMapPixelSource source,
        IExploredMapTileVersionSource? versionSource,
        int texelBudget)
    {
        var task = FillScheduler(() => RefillDirtyCells(
            source,
            versionSource,
            texelBudget,
            BackgroundBatchSeconds));

        // An inline scheduler (tests) finishes before returning, and nothing owns the buffers then.
        _fillTask = task.IsCompleted ? null : task;
        if (task.Exception is { } fault)
        {
            _backgroundFillBroken = true;
            ReportBackgroundFillFailure(fault);
        }
    }

    private static void ReportBackgroundFillFailure(Exception fault) =>
        BackgroundFillFailureReporter?.Invoke(fault);

    /// <summary>
    /// Where a faulted background batch is reported. Set by the widget so the model itself stays
    /// free of engine references (the test assembly has no engine to log to).
    /// </summary>
    internal static Action<Exception>? BackgroundFillFailureReporter { get; set; }

    private void ApplyRequestedContentInvalidation()
    {
        if (_repaintRequested)
        {
            _repaintRequested = false;
            MarkPaintedCellsForRepaint();
        }

        if (!_contentInvalidationRequested)
        {
            return;
        }

        _contentInvalidationRequested = false;
        ClearContent();
    }

    /// <summary>Where map colours get the season from; the widget's default is the live world.</summary>
    internal Func<MapSeason> SeasonSource { get; set; } = static () => MapSeason.Current;

    /// <summary>The map look; the renderer reads it from the settings.</summary>
    internal Func<MapLook> LookSource { get; set; } = static () => MapLook.Flat;

    /// <summary>Paints each texel; the glow layer uses <see cref="MapShading.Glow"/>.</summary>
    internal TerrainPainter Painter { get; set; } = MapShading.Paint;

    /// <summary>Paints the south faces the oblique view shows.</summary>
    internal TerrainPainter SidePainter { get; set; } = MapShading.PaintSide;

    /// <summary>Paints the ground the oblique view shows under tree crowns.</summary>
    internal TerrainPainter FloorPainter { get; set; } = MapShading.PaintFloor;

    /// <summary>
    /// True for the oblique view: texels are then laid out on the map plane (height folded into z,
    /// see <see cref="ObliqueProjection"/>) and a cell shows the columns standing south of it too.
    /// </summary>
    internal Func<bool> ObliqueSource { get; set; } = static () => false;

    private bool _oblique;

    private void MarkPaintedCellsForRepaint()
    {
        if (_fillTask is not null)
        {
            _repaintRequested = true;
            return;
        }

        if (_textureSize <= 0)
        {
            return;
        }

        for (var index = 0; index < _cellDetails.Length; index++)
        {
            if (_cellDetails[index] == CellDetail.Complete)
            {
                _cellDetails[index] = CellDetail.Provisional;
            }
        }
    }

    /// <summary>
    /// Drops every painted texel and repaints from scratch. Version stamps cannot tell a changed
    /// tile apart from a switch to a different world layer (surface/cave), and the latter must not
    /// leave the previous layer's terrain on screen for the seconds a budgeted refill of a large
    /// buffer takes — so the caller announces those switches explicitly.
    /// </summary>
    public void InvalidateContent()
    {
        if (_fillTask is not null)
        {
            // A batch owns the buffers; the next Update clears them once it has finished.
            _contentInvalidationRequested = true;
            return;
        }

        ClearContent();
    }

    private void ClearContent()
    {
        if (_textureSize <= 0)
        {
            return;
        }

        Array.Clear(_pixels);
        Array.Fill(_cellVersions, UnfilledVersion);
        Array.Fill(_cellDetails, CellDetail.Empty);
        _lastSeenMutationVersion = long.MinValue;
        _paintedTiles?.Clear();

        // The cleared buffer has to reach the GPU: dropping the previous world layer is the point.
        Publish(requestUpload: true);
    }

    /// <summary>
    /// Forces the next <see cref="Update"/> to request an upload even if no cell changed — used
    /// after the GPU texture object is (re)created, e.g. on device reset, when its content is gone
    /// while the CPU buffer is still valid.
    /// </summary>
    public void InvalidateUpload()
    {
        if (_textureSize > 0)
        {
            _uploadPending = true;
            _forceNextUpload = true;
        }
    }

    /// <summary>
    /// Blocks the domain must span across the viewport. A rotating viewport sweeps its
    /// circumscribed circle, an unrotated one only needs its longer edge.
    /// </summary>
    private float ViewportExtent(Vector2 viewport) => _options.CoversRotatingViewport
        ? viewport.Length()
        : MathF.Max(viewport.X, viewport.Y);

    /// <summary>
    /// Per axis: the extent the domain must span along world X and Z, in viewport units.
    /// A buffer sized by the screen fits each axis to its own viewport edge (the large map is
    /// north-up, so screen X runs along world X); a square one spans the longer edge both ways.
    /// </summary>
    private (float X, float Z) ViewportExtents(Vector2 viewport)
    {
        if (!_options.MatchScreenPixels || _options.CoversRotatingViewport)
        {
            var extent = ViewportExtent(viewport);
            return (extent, extent);
        }

        return (viewport.X, viewport.Y);
    }

    /// <summary>
    /// Blocks a buffer of this shape can be counted on to cover. Origins are aligned to whole
    /// cells, which costs up to half a cell per side, and the recenter guard consumes another half;
    /// only the remainder may be counted on. The margin follows the cell size, which shrinks as
    /// texels grow — so a coarse texel does not also force a domain covering several times the
    /// viewport (and with it several times the map tiles to read).
    /// </summary>
    private static float DomainCapacity(int textureSize, int texelShift) =>
        (textureSize - (2 * ChooseCellTexels(texelShift))) * TexelSize(texelShift);

    /// <summary>
    /// Tracks how long the requested resolution has been the requested one, so a rebuild can wait
    /// out a gesture instead of firing on every texel size the gesture passes through.
    /// </summary>
    private bool HasResolutionSettled(int textureSize, int textureHeight, int texelShift, double time)
    {
        if (textureSize != _pendingTextureSize
            || textureHeight != _pendingTextureHeight
            || texelShift != _pendingTexelShift)
        {
            _pendingTextureSize = textureSize;
            _pendingTextureHeight = textureHeight;
            _pendingTexelShift = texelShift;
            _pendingResolutionTime = time;
        }

        return time - _pendingResolutionTime >= _options.ResolutionSettleSeconds;
    }

    /// <summary>
    /// <see cref="MiniMapTerrainTextureOptions.MatchScreenPixels"/>: the coarsest texel (a power of
    /// two blocks, as ever) that still shows no bigger than the cap in screen pixels, so it lands
    /// between half the cap and the cap; and a buffer of whole cells big enough to cover the
    /// viewport (with its margin) at the smallest such texel — so its size depends on the viewport
    /// alone and a zoom only ever changes the texel. Past the texel budget the cap grows.
    /// </summary>
    private (int TexelShift, int Width, int Height) ChooseScreenResolution(
        float extentScreenPixelsX,
        float extentScreenPixelsZ,
        float blocksPerScreenPixel,
        int detailTexelsPerBlock)
    {
        var margin = _options.DomainMarginFactor;
        var cap = MathF.Max(_options.MaxScreenPixelsPerTexel, 0.5f);
        int width;
        int height;
        while (true)
        {
            width = WholeCells(extentScreenPixelsX * margin * 2f / cap);
            height = WholeCells(extentScreenPixelsZ * margin * 2f / cap);
            if ((long)width * height <= _options.MaxTexelCount || cap > 256f)
            {
                break;
            }

            cap *= 1.06f;
        }

        var screenPixelsPerBlock = 1f / MathF.Max(blocksPerScreenPixel, 1e-6f);
        var texelShift = -System.Numerics.BitOperations.Log2((uint)Math.Clamp(detailTexelsPerBlock, 1, MaxDetailTexelsPerBlock));
        while (texelShift < MaxTexelShift && TexelSize(texelShift + 1) * screenPixelsPerBlock <= cap)
        {
            texelShift++;
        }

        return (texelShift, width, height);

        // Cells are at most CellTexels across and every cell size divides it; two more cells
        // cover the origin's alignment and the recenter guard (see DomainCapacity).
        static int WholeCells(float texels) =>
            Math.Max(MinTextureSize, (int)(MathF.Ceiling(MathF.Max(texels, 1f) / CellTexels) * CellTexels) + (2 * CellTexels));
    }

    private (int TexelShift, int TextureSize) ChooseResolution(float neededSpanBlocks, int detailTexelsPerBlock)
    {
        var plainMax = Math.Max(MinTextureSize, _options.MaxTextureSize);
        var detailMax = _options.DetailMaxTextureSize > 0 ? Math.Max(MinTextureSize, _options.DetailMaxTextureSize) : plainMax;
        int MaxSize(int shift) => shift < 0 ? detailMax : plainMax;

        var span = Math.Clamp(neededSpanBlocks, 1f, 1 << 24);
        var texelShift = -System.Numerics.BitOperations.Log2((uint)Math.Clamp(detailTexelsPerBlock, 1, MaxDetailTexelsPerBlock));

        // A region read may not straddle a map tile, so a texel can aggregate at most one whole
        // tile; past that the domain has to grow instead of coarsening further.
        while (DomainCapacity(MaxSize(texelShift), texelShift) < span && texelShift < MaxTexelShift)
        {
            texelShift++;
        }

        var maxTextureSize = MaxSize(texelShift);
        var textureSize = MinTextureSize;
        while (textureSize < maxTextureSize && DomainCapacity(textureSize, texelShift) < span)
        {
            textureSize <<= 1;
        }

        return (texelShift, textureSize);
    }

    /// <summary>Returns true when the previous buffer's content was carried into the new one.</summary>
    private bool Reset(
        int textureSize,
        int textureHeight,
        int texelShift,
        float shadingStrength,
        Vector2 center,
        float viewportAspect,
        bool carryOverContent)
    {
        var previousPixels = _pixels;
        var previousSize = _textureSize;
        var previousHeight = _textureHeight;
        var previousTexelShift = _texelShift;
        var previousOriginX = _originX;
        var previousOriginZ = _originZ;
        var carryOver = carryOverContent
            && previousSize > 0
            && previousPixels.Length == previousSize * previousHeight;

        _textureSize = textureSize;
        _textureHeight = textureHeight;
        _texelShift = texelShift;
        _cellTexels = ChooseCellTexels(texelShift);
        _bakedShadingStrength = shadingStrength;
        _pendingTextureSize = 0;
        _pendingTextureHeight = 0;
        _pendingTexelShift = 0;
        var pixelCount = textureSize * textureHeight;
        if (_pixels.Length != pixelCount)
        {
            // The scratch buffer is only wanted for scrolling and resampling, and zeroing a second
            // full-size buffer is a real cost at the larger tiers — leave it until it is needed.
            _pixels = new Rgba32[pixelCount];
            _scratchPixels = [];
        }
        else if (carryOver)
        {
            // The resample reads the previous buffer, so it may not also write into it.
            EnsureScratchPixels(pixelCount);
            (_pixels, _scratchPixels) = (_scratchPixels, _pixels);
        }

        var cellCount = CellsX * CellsZ;
        if (_cellVersions.Length != cellCount)
        {
            _cellVersions = new long[cellCount];
            _scratchCellVersions = new long[cellCount];
            _cellDetails = new CellDetail[cellCount];
            _scratchCellDetails = new CellDetail[cellCount];
        }

        if (_cellRefillOrder.Length != cellCount || viewportAspect != _cellOrderAspect || CellsX != _cellOrderCellsX)
        {
            _cellOrderAspect = viewportAspect;
            _cellOrderCellsX = CellsX;
            _cellRefillOrder = CreateCenterOutOrder(CellsX, CellsZ, viewportAspect);
        }

        Array.Fill(_cellVersions, UnfilledVersion);
        Array.Fill(_cellDetails, CellDetail.Empty);
        _lastSeenMutationVersion = long.MinValue;
        (_originX, _originZ) = AlignOrigin(center);
        if (carryOver)
        {
            Resample(
                previousPixels,
                previousSize,
                previousHeight,
                previousTexelShift,
                previousOriginX,
                previousOriginZ);
        }
        else
        {
            Array.Clear(_pixels);
        }

        // Whether this becomes visible — and so whether it needs uploading — is Publish's call.
        return carryOver;
    }

    /// <summary>
    /// Repaints the new buffer from the previous one so a resolution change keeps whatever terrain
    /// was already on screen — magnified when zooming in, minified when zooming out — instead of
    /// dropping back to a blank buffer and a coarse preview. Nearest-neighbour is enough: the
    /// budgeted refill replaces every texel with true data within seconds, and what this exists to
    /// prevent is the map visibly dissolving each time the zoom crosses a texel-size step.
    /// </summary>
    private void Resample(
        Rgba32[] source,
        int sourceSize,
        int sourceHeight,
        int sourceTexelShift,
        long sourceOriginX,
        long sourceOriginZ)
    {
        var destination = _pixels;
        Array.Clear(destination);

        // Both texel sizes are powers of two, so the world-to-source-texel division is a shift.
        // Distances are counted in the smallest texel there is (a quarter block), which keeps
        // every shift non-negative.
        var texelShift = _texelShift - MinTexelShift;
        var sourceShift = sourceTexelShift - MinTexelShift;
        var deltaX = (_originX - sourceOriginX) << -MinTexelShift;
        var deltaZ = (_originZ - sourceOriginZ) << -MinTexelShift;
        var size = _textureSize;

        // Only the texels that land inside the previous domain can be carried over, and a zoom-out
        // leaves most of the new buffer outside it. Walking just the overlap keeps the rebuild
        // frame proportional to what is actually copied rather than to the whole buffer.
        var sourceSpan = (long)sourceSize << sourceShift;
        var sourceSpanZ = (long)sourceHeight << sourceShift;
        var unitsPerTexel = 1L << texelShift;
        var startX = ClampedTexelBound(-deltaX, unitsPerTexel, size);
        var endX = ClampedTexelBound(sourceSpan - deltaX, unitsPerTexel, size);
        var startZ = ClampedTexelBound(-deltaZ, unitsPerTexel, _textureHeight);
        var endZ = ClampedTexelBound(sourceSpanZ - deltaZ, unitsPerTexel, _textureHeight);
        for (var z = startZ; z < endZ; z++)
        {
            var sourceZ = (deltaZ + ((long)z << texelShift)) >> sourceShift;
            if (sourceZ < 0 || sourceZ >= sourceHeight)
            {
                continue;
            }

            var sourceRow = (int)sourceZ * sourceSize;
            var destinationRow = z * size;
            for (var x = startX; x < endX; x++)
            {
                var sourceX = (deltaX + ((long)x << texelShift)) >> sourceShift;
                if (sourceX >= 0 && sourceX < sourceSize)
                {
                    destination[destinationRow + x] = source[sourceRow + (int)sourceX];
                }
            }
        }

        MarkResampledCells(
            sourceOriginX,
            sourceOriginZ,
            ToBlocks(sourceSize, sourceTexelShift),
            ToBlocks(sourceHeight, sourceTexelShift));
    }

    /// <summary>
    /// First destination texel at or past <paramref name="unitsFromOrigin"/>, clamped to the
    /// buffer.
    /// </summary>
    private static int ClampedTexelBound(long unitsFromOrigin, long unitsPerTexel, int textureSize) =>
        (int)Math.Clamp(
            (long)Math.Ceiling(unitsFromOrigin / (double)unitsPerTexel),
            0,
            textureSize);

    /// <summary>
    /// Marks every cell the resample could have painted as provisional rather than empty: it has
    /// something to show, so the coarse prepass must skip it and go straight to refinement.
    /// </summary>
    private void MarkResampledCells(long sourceOriginX, long sourceOriginZ, long sourceSpanBlocks, long sourceSpanBlocksZ)
    {
        var cells = CellsX;
        var cellBlocks = CellBlocks;
        for (var cellZ = 0; cellZ < CellsZ; cellZ++)
        {
            var startZ = _originZ + (cellZ * cellBlocks);
            if (startZ + cellBlocks <= sourceOriginZ || startZ >= sourceOriginZ + sourceSpanBlocksZ)
            {
                continue;
            }

            for (var cellX = 0; cellX < cells; cellX++)
            {
                var startX = _originX + (cellX * cellBlocks);
                if (startX + cellBlocks <= sourceOriginX
                    || startX >= sourceOriginX + sourceSpanBlocks)
                {
                    continue;
                }

                _cellDetails[(cellZ * cells) + cellX] = CellDetail.Provisional;
            }
        }
    }

    private (long X, long Z) AlignOrigin(Vector2 center)
    {
        var cellBlocks = CellBlocks;
        var x = (long)MathF.Floor(center.X) - (WorkingSpanBlocks / 2);
        var z = (long)MathF.Floor(center.Y) - (WorkingSpanBlocksZ / 2);
        return (RoundAlign(x, cellBlocks), RoundAlign(z, cellBlocks));
    }

    private static long RoundAlign(long value, long alignment) =>
        (long)Math.Floor((value + (alignment / 2.0)) / alignment) * alignment;

    private bool RequiresRecenter(MapTransform transform)
    {
        // A rotating viewport needs coverage for its circumscribed circle around the map center.
        // Recenter once that circle gets within half a cell of the domain's edge.
        var (extentX, extentZ) = ViewportExtents(transform.ViewportSize);
        var neededHalfX = extentX * transform.BlocksPerPixel / 2f;
        var neededHalfZ = extentZ * transform.BlocksPerPixel / 2f;
        var guard = CellBlocks / 2.0;
        var halfX = WorkingSpanBlocks / 2.0;
        var halfZ = WorkingSpanBlocksZ / 2.0;
        var domainCenterX = _originX + halfX;
        var domainCenterZ = _originZ + halfZ;
        return Math.Abs(transform.Center.X - domainCenterX) + neededHalfX > halfX - guard
            || Math.Abs(transform.Center.Y - domainCenterZ) + neededHalfZ > halfZ - guard;
    }

    private void Scroll(Vector2 center)
    {
        var (newOriginX, newOriginZ) = AlignOrigin(center);
        var deltaTexelsX = ToTexels(newOriginX - _originX, _texelShift);
        var deltaTexelsZ = ToTexels(newOriginZ - _originZ, _texelShift);
        if (deltaTexelsX == 0 && deltaTexelsZ == 0)
        {
            return;
        }

        var size = _textureSize;
        var height = _textureHeight;
        EnsureScratchPixels(size * height);
        Array.Clear(_scratchPixels);
        if (Math.Abs(deltaTexelsX) < size && Math.Abs(deltaTexelsZ) < height)
        {
            var copyWidth = size - (int)Math.Abs(deltaTexelsX);
            var sourceX = (int)Math.Max(0, deltaTexelsX);
            var destinationX = (int)Math.Max(0, -deltaTexelsX);
            for (var z = 0; z < height; z++)
            {
                var sourceZ = z + deltaTexelsZ;
                if (sourceZ < 0 || sourceZ >= height)
                {
                    continue;
                }

                Array.Copy(
                    _pixels,
                    ((int)sourceZ * size) + sourceX,
                    _scratchPixels,
                    (z * size) + destinationX,
                    copyWidth);
            }
        }

        (_pixels, _scratchPixels) = (_scratchPixels, _pixels);

        var cells = CellsX;
        var cellsZ = CellsZ;
        var deltaCellsX = deltaTexelsX / _cellTexels;
        var deltaCellsZ = deltaTexelsZ / _cellTexels;
        Array.Fill(_scratchCellVersions, UnfilledVersion);
        Array.Fill(_scratchCellDetails, CellDetail.Empty);
        for (var cellZ = 0; cellZ < cellsZ; cellZ++)
        {
            var sourceZ = cellZ + deltaCellsZ;
            if (sourceZ < 0 || sourceZ >= cellsZ)
            {
                continue;
            }

            for (var cellX = 0; cellX < cells; cellX++)
            {
                var sourceX = cellX + deltaCellsX;
                if (sourceX >= 0 && sourceX < cells)
                {
                    var target = (cellZ * cells) + cellX;
                    var origin = ((int)sourceZ * cells) + (int)sourceX;
                    _scratchCellVersions[target] = _cellVersions[origin];
                    _scratchCellDetails[target] = _cellDetails[origin];
                }
            }
        }

        (_cellVersions, _scratchCellVersions) = (_scratchCellVersions, _cellVersions);
        (_cellDetails, _scratchCellDetails) = (_scratchCellDetails, _cellDetails);
        _originX = newOriginX;
        _originZ = newOriginZ;
        _uploadPending = true;
        _forceNextUpload = true;
    }

    private void PollVersions(IExploredMapTileVersionSource? versionSource, double time)
    {
        if (versionSource is null
            || time - _lastVersionPollTime < _options.VersionPollIntervalSeconds)
        {
            return;
        }

        _lastVersionPollTime = time;

        // Stamping a cell costs one lookup per map tile it covers, so a zoomed-out domain can
        // sweep millions of tiles per poll. Past the budget, stop polling entirely: at that zoom a
        // texel already averages a whole tile, so live edits are invisible anyway, and the next
        // scroll or zoom repaints from scratch.
        var cells = CellsX;
        var cellsZ = CellsZ;
        var scanTiles = (long)cells * cellsZ * TilesPerCell;
        if (scanTiles > _options.MaxVersionScanTilesPerPoll)
        {
            return;
        }

        var mutationVersion = versionSource.MutationVersion;
        if (mutationVersion == _lastSeenMutationVersion)
        {
            return;
        }

        _lastSeenMutationVersion = mutationVersion;
        for (var cellZ = 0; cellZ < cellsZ; cellZ++)
        {
            for (var cellX = 0; cellX < cells; cellX++)
            {
                var index = (cellZ * cells) + cellX;
                if (_cellDetails[index] == CellDetail.Empty)
                {
                    continue;
                }

                if (_cellVersions[index] != GetCellVersion(versionSource, cellX, cellZ))
                {
                    // Keep the stale pixels on screen and queue a full repaint: blanking here
                    // would make explored terrain flicker out while the player walks around.
                    _cellDetails[index] = CellDetail.Provisional;
                }
            }
        }
    }

    private long GetCellVersion(IExploredMapTileVersionSource versionSource, int cellX, int cellZ)
    {
        // Cell origins are aligned to whole 64-block map tiles, so a cell covers exactly
        // TexelBlocks x TexelBlocks tiles; its stamp is the newest stamp of any covered tile.
        var tileStartX = (int)((_originX + (cellX * CellBlocks)) >> 6);
        var tileStartZ = (int)((_originZ + (cellZ * CellBlocks)) >> 6);
        // A detailed cell lies inside one tile; its corners and shadow edges read past it, but those
        // tiles' own changes reach it through the relief baker, which rewrites the tiles they shade.
        var tilesPerSide = _texelShift >= 0 ? 1 << _texelShift : 1;
        var version = long.MinValue + 1;

        // An oblique cell also shows columns standing south of it (high ground drawn further
        // north) and north of it (low ground drawn further south).
        var tilesBefore = 0;
        var tilesAfter = 0;
        if (_oblique)
        {
            tilesBefore = (int)Math.Ceiling(ObliqueProjection.Slope * ObliqueProjection.MaximumRise / MapTile.Size) + 1;
            tilesAfter = (int)Math.Ceiling(ObliqueProjection.Slope * ObliqueProjection.MaximumDrop / MapTile.Size) + 1;
        }

        for (var z = -tilesBefore; z < tilesPerSide + tilesAfter; z++)
        {
            for (var x = 0; x < tilesPerSide; x++)
            {
                version = Math.Max(
                    version,
                    versionSource.GetTileMutationVersion(tileStartX + x, tileStartZ + z));
            }
        }

        return version;
    }

    private void RefillDirtyCells(
        IExploredMapPixelSource source,
        IExploredMapTileVersionSource? versionSource,
        int texelBudget,
        double timeBudgetSeconds)
    {
        _fillVersionSource = versionSource;
        var costPerCell = CellRefillCost(coarse: false);
        var coarseCostPerCell = CellRefillCost(coarse: true);
        var deadline = timeBudgetSeconds > 0.0
            ? RefillTimestampProvider() + (long)(timeBudgetSeconds * Stopwatch.Frequency)
            : (long?)null;
        IExploredMapReadSession? session = null;
        try
        {
            if (_options.UseCoarsePrepass)
            {
                // Preview every unpainted cell first: a complete blocky map beats a sharp map that
                // is still mostly empty, and the refinement below then works on a visible map.
                foreach (var index in _cellRefillOrder)
                {
                    if (texelBudget < coarseCostPerCell || IsOutOfTime(deadline))
                    {
                        break;
                    }

                    if (_cellDetails[index] != CellDetail.Empty)
                    {
                        continue;
                    }

                    session ??= source.BeginReadSession();
                    FillCell(session, versionSource, index, coarse: true);
                    texelBudget -= coarseCostPerCell;
                }
            }

            foreach (var index in _cellRefillOrder)
            {
                if (texelBudget < costPerCell || IsOutOfTime(deadline))
                {
                    break;
                }

                if (_cellDetails[index] == CellDetail.Complete)
                {
                    continue;
                }

                session ??= source.BeginReadSession();
                FillCell(session, versionSource, index, coarse: false);
                texelBudget -= costPerCell;
            }
        }
        finally
        {
            session?.Dispose();
        }
    }

    private bool IsOutOfTime(long? deadline) =>
        deadline.HasValue && RefillTimestampProvider() - deadline.Value >= 0;

    /// <summary>
    /// What refilling one cell costs, in budget units. Texels written are only part of it: the
    /// dominant term is faulting in the map tiles the cell covers (a snapshot, and for a full pass
    /// its region-sum table), and a cell covers more tiles the further out the map is zoomed.
    /// Measured on a desktop CPU, one tile costs about as much as 400 texels for a full pass and
    /// about half that for a coarse one, which point-samples and so never builds region sums.
    /// </summary>
    private int CellRefillCost(bool coarse)
    {
        const int fullTileCostInTexels = 400;
        var texelsPerCell = _cellTexels * _cellTexels;
        var tilesPerCell = TilesPerCell;
        return coarse
            ? (texelsPerCell / CoarseFactor) + (tilesPerCell * (fullTileCostInTexels / 2))
            : texelsPerCell + (tilesPerCell * fullTileCostInTexels);
    }

    private void FillCell(
        IExploredMapReadSession session,
        IExploredMapTileVersionSource? versionSource,
        int index,
        bool coarse)
    {
        var cells = CellsX;
        var cellX = index % cells;
        var cellZ = index / cells;
        var stamp = versionSource is null ? 0L : GetCellVersion(versionSource, cellX, cellZ);
        if (coarse)
        {
            FillCellCoarse(session, cellX, cellZ);
        }
        else
        {
            FillCell(session, cellX, cellZ);
        }

        _cellVersions[index] = stamp;
        _cellDetails[index] = coarse ? CellDetail.Provisional : CellDetail.Complete;
        _uploadPending = true;
    }

    private void FillCell(IExploredMapReadSession session, int cellX, int cellZ)
    {
        if (_oblique)
        {
            FillCellOblique(session, cellX, cellZ, columnStep: 1);
            return;
        }

        if (_texelShift < 0)
        {
            FillCellDetailed(session, cellX, cellZ);
            return;
        }

        var size = _textureSize;
        var texelBlocks = 1 << _texelShift;
        var aggregate = texelBlocks > 1 ? session as IExploredMapAggregateReadSession : null;
        var paint = _fillPaint with { Strength = _bakedShadingStrength };
        var startTexelX = cellX * _cellTexels;
        var startTexelZ = cellZ * _cellTexels;
        var cellWorldX = _originX + ((long)startTexelX * texelBlocks);
        var cellWorldZ = _originZ + ((long)startTexelZ * texelBlocks);
        var worldInRange = IsWorldInRange(cellWorldX, cellWorldZ);
        if (worldInRange && UsesPaintedTiles)
        {
            FillCellFromPaintedTiles(session, startTexelX, startTexelZ, cellWorldX, cellWorldZ);
            return;
        }

        if (worldInRange && aggregate is not null && _fillLight is { } light && _texelShift > LiveLightShiftReach && !_oblique)
        {
            FillCellLitFromAverages(aggregate, light, paint, texelBlocks, cellWorldX, cellWorldZ, startTexelX, startTexelZ);
            return;
        }

        for (var z = 0; z < _cellTexels; z++)
        {
            var rowIndex = ((startTexelZ + z) * size) + startTexelX;
            if (!worldInRange)
            {
                Array.Clear(_pixels, rowIndex, _cellTexels);
                continue;
            }

            var worldZ = (int)(cellWorldZ + ((long)z * texelBlocks));
            for (var x = 0; x < _cellTexels; x++)
            {
                var worldX = (int)(cellWorldX + ((long)x * texelBlocks));
                var found = aggregate is not null
                    ? aggregate.TryGetExploredTerrainRegion(
                        worldX,
                        worldZ,
                        texelBlocks,
                        texelBlocks,
                        out var pixel)
                    : session.TryGetExploredTerrainPixel(worldX, worldZ, out pixel);

                // Bake relief shading at full brightness; the day/night tint is applied per frame
                // by the widget as a vertex color, so light changes never invalidate this cache.
                _pixels[rowIndex + x] = found
                    ? Painter(
                        pixel,
                        SeasonalTerrainColor.Resolve(pixel.Color, pixel.Season, _fillSeason),
                        paint)
                    : default;
            }
        }
    }

    /// <summary>
    /// Whether texels of a block or more come from <see cref="PaintedTileCache"/>: the terrain painter
    /// (not the glow layer), from above, with the recorded light. The live sun lights far texels
    /// from their average heights instead (<see cref="FillCellLitFromAverages"/>).
    /// </summary>
    private bool UsesPaintedTiles =>
        _options.PaintedTileBudgetBytes > 0 && Painter == MapShading.Paint && _fillLight is null && !_oblique && _texelShift >= 0;

    /// <summary>
    /// Paints a cell from its tiles' painted levels: a texel of 2^s blocks is level s of its tile,
    /// and past a tile (s above <see cref="PaintedTileCache.TopLevel"/>) the average of the tiles'
    /// single texels. Cells are aligned to whole tiles.
    /// </summary>
    private void FillCellFromPaintedTiles(
        IExploredMapReadSession session,
        int startTexelX,
        int startTexelZ,
        long cellWorldX,
        long cellWorldZ)
    {
        _paintedTiles ??= new PaintedTileCache(_options.PaintedTileBudgetBytes);
        var key = new PaintedTileCache.PaintKey(
            _fillPaint with { Strength = _bakedShadingStrength },
            _fillSeason,
            MapTopPatterns.Version,
            MapTopPatterns.Strength);
        var size = _textureSize;
        var n = _cellTexels;
        var shift = _texelShift;
        var tileX0 = (int)(cellWorldX >> 6);
        var tileZ0 = (int)(cellWorldZ >> 6);
        if (shift <= PaintedTileCache.TopLevel)
        {
            var side = PaintedTileCache.LevelSide(shift);
            var tiles = Math.Max(1, n / side);
            for (var tz = 0; tz < tiles; tz++)
            {
                for (var tx = 0; tx < tiles; tx++)
                {
                    var level = PaintedTile(session, tileX0 + tx, tileZ0 + tz, key, shift);
                    for (var z = 0; z < side; z++)
                    {
                        var target = _pixels.AsSpan(((startTexelZ + (tz * side) + z) * size) + startTexelX + (tx * side), side);
                        if (level is null)
                        {
                            target.Clear();
                        }
                        else
                        {
                            level.AsSpan(z * side, side).CopyTo(target);
                        }
                    }
                }
            }

            return;
        }

        // A texel spans span x span tiles: average their single texels (premultiplied, an
        // unexplored tile counting as zero), as the levels themselves do.
        var span = 1 << (shift - PaintedTileCache.TopLevel);
        var count = span * span;
        for (var z = 0; z < n; z++)
        {
            var row = ((startTexelZ + z) * size) + startTexelX;
            for (var x = 0; x < n; x++)
            {
                int r = 0, g = 0, b = 0, a = 0;
                for (var dz = 0; dz < span; dz++)
                {
                    for (var dx = 0; dx < span; dx++)
                    {
                        if (PaintedTile(session, tileX0 + (x * span) + dx, tileZ0 + (z * span) + dz, key, PaintedTileCache.TopLevel) is { } top)
                        {
                            var texel = top[0];
                            r += texel.R;
                            g += texel.G;
                            b += texel.B;
                            a += texel.A;
                        }
                    }
                }

                var half = count / 2;
                _pixels[row + x] = new Rgba32((byte)((r + half) / count), (byte)((g + half) / count), (byte)((b + half) / count), (byte)((a + half) / count));
            }
        }
    }

    private Rgba32[]? PaintedTile(IExploredMapReadSession session, int tileX, int tileZ, in PaintedTileCache.PaintKey key, int level)
    {
        var version = _fillVersionSource?.GetTileMutationVersion(tileX, tileZ) ?? 0L;
        return _paintedTiles!.Get(session, tileX, tileZ, version, key, level);
    }

    /// <summary>Painted tiles held and painted so far (the lab reads these).</summary>
    internal int PaintedTileCount => _paintedTiles?.Count ?? 0;

    internal int PaintedTilePaints => _paintedTiles?.PaintCount ?? 0;

    /// <summary>
    /// Paints a far-out cell under the live sun: each texel's slope shade is worked out from the
    /// average heights of it and the texels around it, for the sun of the moment, instead of
    /// averaging the slope shades recorded for the fixed sun (which would turn the slopes back to
    /// the north-west as soon as the map was zoomed out). Shadows stay the recorded ones, faded
    /// by the sun's strength: a texel this size averages them anyway. One read per texel and a
    /// ring around the cell, so it costs a little more than an ordinary fill.
    /// </summary>
    private void FillCellLitFromAverages(
        IExploredMapAggregateReadSession aggregate,
        MapLight light,
        in MapPaint paint,
        int texelBlocks,
        long cellWorldX,
        long cellWorldZ,
        int startTexelX,
        int startTexelZ)
    {
        var n = _cellTexels;
        var side = n + 2;
        if (_fillHeights.Length < side * side)
        {
            _fillHeights = new float[side * side];
            _fillPixels = new MapTerrainPixel[n * n];
            _fillFound = new bool[n * n];
        }

        for (var z = 0; z < side; z++)
        {
            var worldZ = cellWorldZ + ((long)(z - 1) * texelBlocks);
            for (var x = 0; x < side; x++)
            {
                var worldX = cellWorldX + ((long)(x - 1) * texelBlocks);
                var inner = x >= 1 && x <= n && z >= 1 && z <= n;
                var pixel = default(MapTerrainPixel);
                var found = worldX >= int.MinValue && worldZ >= int.MinValue
                    && worldX + texelBlocks <= int.MaxValue && worldZ + texelBlocks <= int.MaxValue
                    && aggregate.TryGetExploredTerrainRegion((int)worldX, (int)worldZ, texelBlocks, texelBlocks, out pixel);
                if (!found)
                {
                    pixel = default;
                }

                _fillHeights[(z * side) + x] = found && pixel.Relief.IsKnown ? pixel.Relief.Height : float.NaN;
                if (inner)
                {
                    _fillPixels[((z - 1) * n) + (x - 1)] = pixel;
                    _fillFound[((z - 1) * n) + (x - 1)] = found;
                }
            }
        }

        var (lightX, lightY, lightZ) = light.Vector;
        var strength = Math.Clamp(light.Strength, 0f, 1f);
        var size = _textureSize;
        for (var z = 0; z < n; z++)
        {
            var rowIndex = ((startTexelZ + z) * size) + startTexelX;
            for (var x = 0; x < n; x++)
            {
                var pixel = _fillPixels[(z * n) + x];
                if (!_fillFound[(z * n) + x])
                {
                    _pixels[rowIndex + x] = default;
                    continue;
                }

                var center = _fillHeights[((z + 1) * side) + x + 1];
                if (!float.IsNaN(center))
                {
                    float At(int dx, int dz)
                    {
                        var h = _fillHeights[((z + 1 + dz) * side) + x + 1 + dx];
                        return float.IsNaN(h) ? center : h;
                    }

                    var gradientX = (At(1, 0) - At(-1, 0)) / (2f * texelBlocks);
                    var gradientZ = (At(0, 1) - At(0, -1)) / (2f * texelBlocks);
                    var slope = TerrainHeightShading.CalculateSlope(gradientX, gradientZ, lightX, lightY, lightZ);
                    pixel = pixel with { HeightShade = MapTileSnapshot.ContrastShade(slope, strength) };
                }

                _pixels[rowIndex + x] = Painter(
                    pixel,
                    SeasonalTerrainColor.Resolve(pixel.Color, pixel.Season, _fillSeason),
                    paint);
            }
        }
    }

    /// <summary>
    /// Paints a cell from one point sample per <see cref="CoarseFactor"/> square of texels. Point
    /// sampling is what makes this cheap: it never touches a tile's region-sum table, which is the
    /// dominant cost of a full fill and is built per tile on first aggregate read.
    /// </summary>
    /// <summary>
    /// Paints a cell of the oblique view a map column at a time (<see cref="ObliqueProjection.SweepColumn"/>).
    /// A coarse pass sweeps every <paramref name="columnStep"/>-th column and copies it sideways.
    /// </summary>
    /// <summary>
    /// Paints a cell whose texels are smaller than a block (<see cref="MapDetailPainter"/>).
    /// </summary>
    private void FillCellDetailed(IExploredMapReadSession session, int cellX, int cellZ)
    {
        var size = _textureSize;
        var texelsPerBlock = 1 << -_texelShift;
        var startTexelX = cellX * _cellTexels;
        var startTexelZ = cellZ * _cellTexels;
        var cellWorldX = _originX + ToBlocks(startTexelX, _texelShift);
        var cellWorldZ = _originZ + ToBlocks(startTexelZ, _texelShift);
        if (!IsWorldInRange(cellWorldX - MapDetailPainter.Ring, cellWorldZ - MapDetailPainter.Ring)
            || cellWorldX + CellBlocks + MapDetailPainter.Reach > int.MaxValue
            || cellWorldZ + CellBlocks + MapDetailPainter.Reach > int.MaxValue)
        {
            for (var z = 0; z < _cellTexels; z++)
            {
                Array.Clear(_pixels, ((startTexelZ + z) * size) + startTexelX, _cellTexels);
            }

            return;
        }

        _detailPainter ??= new MapDetailPainter();
        _detailPainter.Amount = _fillDetail;
        _detailPainter.Paint(
            session,
            (int)cellWorldX,
            (int)cellWorldZ,
            _cellTexels / texelsPerBlock,
            texelsPerBlock,
            _fillPaint with { Strength = _bakedShadingStrength },
            _fillSeason,
            _pixels,
            (startTexelZ * size) + startTexelX,
            size);
    }

    /// <summary>How much of the detail shows at a zoom, 0..1 in quarter steps (see the options' fade).</summary>
    internal float DetailAmount(float blocksPerPixel)
    {
        var start = _options.DetailFadeStartBlocksPerPixel;
        var full = _options.DetailFullBlocksPerPixel;
        if (!(start > full) || !float.IsFinite(blocksPerPixel))
        {
            return 1f;
        }

        var amount = Math.Clamp((start - blocksPerPixel) / (start - full), 0f, 1f);
        return MathF.Round(amount * 4f) / 4f;
    }

    private void FillCellOblique(IExploredMapReadSession session, int cellX, int cellZ, int columnStep)
    {
        if (_texelShift < 0)
        {
            FillCellObliqueFine(session, cellX, cellZ, detailed: columnStep == 1);
            return;
        }

        var size = _textureSize;
        var texelBlocks = 1 << Math.Max(0, _texelShift);
        var aggregate = texelBlocks > 1 ? session as IExploredMapAggregateReadSession : null;
        var paint = _fillPaint with { Strength = _bakedShadingStrength };
        var season = _fillSeason;
        var startTexelX = cellX * _cellTexels;
        var startTexelZ = cellZ * _cellTexels;
        var cellWorldX = _originX + ((long)startTexelX * texelBlocks);
        var cellPlaneZ = _originZ + ((long)startTexelZ * texelBlocks);
        for (var z = 0; z < _cellTexels; z++)
        {
            Array.Clear(_pixels, ((startTexelZ + z) * size) + startTexelX, _cellTexels);
        }

        if (!IsWorldInRange(cellWorldX, cellPlaneZ))
        {
            return;
        }

        ObliqueProjection.ColumnReader read = aggregate is not null
            ? (int x, int z, out MapTerrainPixel pixel) =>
                aggregate.TryGetExploredTerrainRegion(x, z, texelBlocks, texelBlocks, out pixel)
            : (int x, int z, out MapTerrainPixel pixel) => session.TryGetExploredTerrainPixel(x, z, out pixel);
        var pixels = _pixels;
        var painter = Painter;
        var sidePainter = SidePainter;
        var floorPainter = FloorPainter;
        for (var x = 0; x < _cellTexels; x += columnStep)
        {
            var worldX = (int)(cellWorldX + ((long)x * texelBlocks));
            var column = startTexelX + x;
            var width = Math.Min(columnStep, _cellTexels - x);
            ObliqueProjection.SweepColumn(
                worldX,
                cellPlaneZ,
                texelBlocks,
                _cellTexels,
                read,
                (index, face, _, pixel) =>
                {
                    var color = SeasonalTerrainColor.Resolve(pixel.Color, pixel.Season, season);
                    var painted = face switch
                    {
                        ObliqueProjection.Face.Top => painter(pixel, color, paint),
                        ObliqueProjection.Face.Side => sidePainter(pixel, color, paint),
                        _ => floorPainter(pixel, color, paint),
                    };
                    pixels.AsSpan(((startTexelZ + index) * size) + column, width).Fill(painted);
                });
        }
    }

    /// <summary>One picture cell of an oblique column: which face of which block it shows, and where on it.</summary>
    private struct ObliqueTexel
    {
        public ObliqueProjection.Face Face;
        public int Z;
        public float Offset;
        public MapTerrainPixel Pixel;
    }

    private ObliqueTexel[] _obliqueTexels = [];
    private Rgba32[] _obliqueTops = [];

    /// <summary>
    /// Paints a cell of the oblique view whose texels are smaller than a block. Each block column is
    /// swept once (<see cref="ObliqueProjection.SweepColumnFine"/>); the tops seen take their texels from
    /// the same detailed picture the view from above draws (<see cref="MapDetailPainter"/>: corners,
    /// outlines, shadows, grain), painted for just the blocks whose tops show; south faces are drawn a
    /// block at a time, each a little darker toward its foot, so a cliff reads as stacked blocks.
    /// <paramref name="detailed"/> false (the provisional pass) paints each face one colour.
    /// </summary>
    private void FillCellObliqueFine(IExploredMapReadSession session, int cellX, int cellZ, bool detailed)
    {
        var size = _textureSize;
        var n = 1 << -_texelShift;
        var count = _cellTexels;
        var blocks = count / n;
        var paint = _fillPaint with { Strength = _bakedShadingStrength };
        var season = _fillSeason;
        var startTexelX = cellX * count;
        var startTexelZ = cellZ * count;
        var cellWorldX = _originX + ToBlocks(startTexelX, _texelShift);
        var cellPlaneZ = _originZ + ToBlocks(startTexelZ, _texelShift);
        for (var z = 0; z < count; z++)
        {
            Array.Clear(_pixels, ((startTexelZ + z) * size) + startTexelX, count);
        }

        // Tops from as far south and north as the sweep reads, with the painter's ring and reach.
        var rise = (long)Math.Ceiling(ObliqueProjection.Slope * ObliqueProjection.MaximumRise) + 2;
        var drop = (long)Math.Ceiling(ObliqueProjection.Slope * ObliqueProjection.MaximumDrop) + 2;
        if (!IsWorldInRange(cellWorldX - MapDetailPainter.Ring, cellPlaneZ - rise - MapDetailPainter.Ring)
            || cellWorldX + blocks + MapDetailPainter.Reach > int.MaxValue
            || cellPlaneZ + blocks + drop + MapDetailPainter.Reach > int.MaxValue)
        {
            return;
        }

        if (_obliqueTexels.Length < count * blocks)
        {
            _obliqueTexels = new ObliqueTexel[count * blocks];
        }

        var texels = _obliqueTexels;
        Array.Clear(texels, 0, count * blocks);
        ObliqueProjection.ColumnReader read = (int x, int z, out MapTerrainPixel pixel) => session.TryGetExploredTerrainPixel(x, z, out pixel);
        var column = 0;
        var topMin = int.MaxValue;
        var topMax = int.MinValue;
        ObliqueProjection.FineEmit emit = (int index, ObliqueProjection.Face face, int z, in MapTerrainPixel pixel, float offset) =>
        {
            ref var texel = ref texels[(column * count) + index];
            texel.Face = face;
            texel.Z = z;
            texel.Offset = offset;
            texel.Pixel = pixel;
            if (face == ObliqueProjection.Face.Top)
            {
                topMin = Math.Min(topMin, z);
                topMax = Math.Max(topMax, z);
            }
        };
        for (column = 0; column < blocks; column++)
        {
            ObliqueProjection.SweepColumnFine((int)(cellWorldX + column), cellPlaneZ, 1.0 / n, count, read, emit);
        }

        // The tops seen, painted as the view from above paints them, a block's texels in its square.
        var topStride = blocks * n;
        var topRows = detailed && topMin <= topMax ? topMax - topMin + 1 : 0;
        if (topRows > 0)
        {
            if (_obliqueTops.Length < topStride * topRows * n)
            {
                _obliqueTops = new Rgba32[topStride * topRows * n];
            }

            _detailPainter ??= new MapDetailPainter();
            _detailPainter.Amount = _fillDetail;
            _detailPainter.Paint(session, (int)cellWorldX, topMin, blocks, topRows, n, paint, season, _obliqueTops, 0, topStride);
        }

        var painter = Painter;
        var sidePainter = SidePainter;
        var floorPainter = FloorPainter;
        var pixels = _pixels;
        for (column = 0; column < blocks; column++)
        {
            for (var index = 0; index < count; index++)
            {
                ref var texel = ref texels[(column * count) + index];
                if (texel.Face == ObliqueProjection.Face.None)
                {
                    continue;
                }

                var row = ((startTexelZ + index) * size) + startTexelX + (column * n);
                if (texel.Face == ObliqueProjection.Face.Top && topRows > 0)
                {
                    var tz = Math.Clamp((int)(texel.Offset * n), 0, n - 1);
                    var source = ((((texel.Z - topMin) * n) + tz) * topStride) + (column * n);
                    _obliqueTops.AsSpan(source, n).CopyTo(pixels.AsSpan(row, n));
                    continue;
                }

                var color = SeasonalTerrainColor.Resolve(texel.Pixel.Color, texel.Pixel.Season, season);
                var painted = texel.Face switch
                {
                    ObliqueProjection.Face.Top => painter(texel.Pixel, color, paint),
                    ObliqueProjection.Face.Side => sidePainter(texel.Pixel, color, paint),
                    _ => floorPainter(texel.Pixel, color, paint),
                };
                if (detailed && texel.Face == ObliqueProjection.Face.Side)
                {
                    painted = MapTopPatterns.Apply(painted, SideShade(texel.Offset, n));
                }

                pixels.AsSpan(row, n).Fill(painted);
            }
        }
    }

    /// <summary>How much darker a south face is <paramref name="offset"/> (plane units, negative) below its top edge.</summary>
    internal static float SideShade(float offset, int texelsPerBlock)
    {
        var depth = -offset / ObliqueProjection.Slope;
        var within = depth - MathF.Floor(depth);
        var shade = 1f - (SideFootShade * within);
        // Four texels a block are enough to draw the seam under each block.
        if (texelsPerBlock >= 4 && within >= 1f - (1f / (texelsPerBlock * ObliqueProjection.Slope)))
        {
            shade *= SideSeamShade;
        }

        return shade;
    }

    /// <summary>A south face's foot against its top, per block.</summary>
    private const float SideFootShade = 0.12f;

    /// <summary>The seam between one block's south face and the next one down.</summary>
    private const float SideSeamShade = 0.86f;

    private void FillCellCoarse(IExploredMapReadSession session, int cellX, int cellZ)
    {
        if (_oblique)
        {
            FillCellOblique(session, cellX, cellZ, columnStep: CoarseFactor);
            return;
        }

        var size = _textureSize;
        var shift = _texelShift;
        var paint = _fillPaint with { Strength = _bakedShadingStrength };
        var startTexelX = cellX * _cellTexels;
        var startTexelZ = cellZ * _cellTexels;
        var cellWorldX = _originX + ToBlocks(startTexelX, shift);
        var cellWorldZ = _originZ + ToBlocks(startTexelZ, shift);
        if (!IsWorldInRange(cellWorldX, cellWorldZ))
        {
            for (var z = 0; z < _cellTexels; z++)
            {
                Array.Clear(_pixels, ((startTexelZ + z) * size) + startTexelX, _cellTexels);
            }

            return;
        }

        for (var blockZ = 0; blockZ < _cellTexels; blockZ += CoarseFactor)
        {
            var worldZ = (int)(cellWorldZ + ToBlocks(blockZ, shift));
            for (var blockX = 0; blockX < _cellTexels; blockX += CoarseFactor)
            {
                var worldX = (int)(cellWorldX + ToBlocks(blockX, shift));
                var color = session.TryGetExploredTerrainPixel(worldX, worldZ, out var pixel)
                    ? Painter(
                        pixel,
                        SeasonalTerrainColor.Resolve(pixel.Color, pixel.Season, _fillSeason),
                        paint)
                    : default;
                for (var z = 0; z < CoarseFactor; z++)
                {
                    var rowIndex = ((startTexelZ + blockZ + z) * size) + startTexelX + blockX;
                    _pixels.AsSpan(rowIndex, CoarseFactor).Fill(color);
                }
            }
        }
    }

    private bool IsWorldInRange(long cellWorldX, long cellWorldZ) =>
        cellWorldX >= int.MinValue
        && cellWorldZ >= int.MinValue
        && cellWorldX + CellBlocks <= int.MaxValue
        && cellWorldZ + CellBlocks <= int.MaxValue;

    private bool ConsumeUploadRequest(double time)
    {
        if (!_uploadPending)
        {
            return false;
        }

        if (!_forceNextUpload && time - _lastUploadTime < _options.UploadMinIntervalSeconds)
        {
            return false;
        }

        _uploadPending = false;
        _forceNextUpload = false;
        _lastUploadTime = time;
        return true;
    }

    /// <summary>
    /// Blocks the domain spans across the viewport's short edge relative to its long one, or 1 for
    /// a viewport that rotates under the buffer. Refill order follows this so a wide screen fills
    /// what it can actually show before it fills the domain's off-screen top and bottom.
    /// </summary>
    private float ViewportAspect(Vector2 viewport) => _options.CoversRotatingViewport
        ? 1f
        : Math.Clamp(viewport.Y / viewport.X, 0.25f, 4f);

    private static int[] CreateCenterOutOrder(int cellsX, int cellsZ, float viewportAspect)
    {
        var order = Enumerable.Range(0, cellsX * cellsZ).ToArray();
        var centerX = (cellsX - 1) / 2f;
        var centerZ = (cellsZ - 1) / 2f;
        // A buffer already fitted to the viewport's shape fills by distance alone.
        var zWeight = cellsX == cellsZ ? 1f / (viewportAspect * viewportAspect) : 1f;
        return order
            .OrderBy(index =>
            {
                var x = (index % cellsX) - centerX;
                var z = (index / cellsX) - centerZ;
                return (x * x) + (z * z * zWeight);
            })
            .ToArray();
    }
}

/// <summary>
/// Builds the screen-space triangles (with texture coordinates) that present the cached terrain
/// texture: the world-aligned domain quad transformed to screen, clipped to the map shape, and
/// fan-triangulated. UVs are recovered per clipped vertex through the inverse map transform, so
/// rotation and partial clipping need no special casing.
/// </summary>
internal static class MiniMapTerrainTextureQuad
{
    public readonly record struct Vertex(Vector2 Position, Vector2 TexCoord);

    public static IReadOnlyList<Vertex> BuildTriangles(
        MapTransform transform,
        MapShapeGeometry geometry,
        long originX,
        long originZ,
        long spanBlocks) =>
        BuildTriangles(transform, geometry, originX, originZ, spanBlocks, spanBlocks);

    public static IReadOnlyList<Vertex> BuildTriangles(
        MapTransform transform,
        MapShapeGeometry geometry,
        long originX,
        long originZ,
        long spanBlocks,
        long spanBlocksZ)
    {
        if (spanBlocks <= 0 || spanBlocksZ <= 0)
        {
            return [];
        }

        var corners = new[]
        {
            transform.WorldToScreen(new Vector2(originX, originZ)),
            transform.WorldToScreen(new Vector2(originX + spanBlocks, originZ)),
            transform.WorldToScreen(new Vector2(originX + spanBlocks, originZ + spanBlocksZ)),
            transform.WorldToScreen(new Vector2(originX, originZ + spanBlocksZ)),
        };
        var clipped = geometry.ClipPolygon(corners);
        if (clipped.Count < 3)
        {
            return [];
        }

        var vertices = new List<Vertex>((clipped.Count - 2) * 3);
        var first = ToVertex(clipped[0], transform, originX, originZ, spanBlocks, spanBlocksZ);
        for (var index = 1; index < clipped.Count - 1; index++)
        {
            vertices.Add(first);
            vertices.Add(ToVertex(clipped[index], transform, originX, originZ, spanBlocks, spanBlocksZ));
            vertices.Add(ToVertex(clipped[index + 1], transform, originX, originZ, spanBlocks, spanBlocksZ));
        }

        return vertices;
    }

    private static Vertex ToVertex(
        Vector2 screen,
        MapTransform transform,
        long originX,
        long originZ,
        long spanBlocks,
        long spanBlocksZ)
    {
        var world = transform.ScreenToWorld(screen);
        return new Vertex(
            screen,
            new Vector2(
                (world.X - originX) / spanBlocks,
                (world.Y - originZ) / spanBlocksZ));
    }
}
