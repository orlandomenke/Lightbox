using System.Globalization;
using System.Runtime.CompilerServices;
using Lightbox.Core.Documents;
using SkiaSharp;

namespace Lightbox.Raster;

/// <summary>
/// frameId → materialized SKBitmap, LRU-evicted. Owned and used by the UI
/// thread only. Invalidate a frame after mutating it (e.g. committing a
/// stroke); invalidate everything after undo/redo or document load.
/// </summary>
public sealed class FrameBitmapCache : IDisposable, IPictureStore
{
    /// <summary>
    /// Pictures are held by total bytes, not by count: a hundred of them is
    /// nothing at 960×540 (200 MB) and 3 GB at 4K. Small documents therefore
    /// keep a deep cache while large ones stay within a sane footprint.
    /// </summary>
    public static long ByteBudget { get; set; } = MemoryBudget.FrameCache();

    /// <summary>
    /// Keep at least this many where the budget allows, so onion skin does not
    /// thrash. It is a preference, not a floor — see the eviction loop.
    /// </summary>
    private const int MinFrames = 6;

    /// <summary>
    /// A count only so that tiny pictures cannot grow the list without end: the
    /// byte budget is what bounds this cache. It was 96 when an entry was a
    /// whole frame (M15c); an entry is one drawing on one layer now, so 96 held
    /// three frames of a 30-layer document against a budget with room for
    /// sixteen, and flipping re-rendered what it had a moment before (the lab,
    /// 2026-10-10: 1.2 s a flip).
    /// </summary>
    private const int MaxFrames = 4096;

    /// <summary>How many pictures the cache holds at most, whatever the byte budget.</summary>
    public static int MaxEntries => MaxFrames;

    /// <summary>
    /// Which end of the queue eviction takes from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>An LRU against a sequential scan has a zero hit rate</b>, and playing,
    /// scrubbing and exporting are all sequential scans. Walking a sheet longer
    /// than the cache evicts the frames at the start to make room for the ones
    /// at the end, so when the playhead comes round again everything it is
    /// about to ask for has just been thrown away. Not degraded — zero. The
    /// cache stops being a cache and every frame is re-rasterised from strokes
    /// (B28).
    /// </para>
    /// <para>
    /// Evicting the <em>most</em> recent instead is the textbook answer, and it
    /// works because it stops the scan destroying itself: the frames that
    /// arrived first stay put and the tail of the sheet fights over what is
    /// left. A 96-frame scene against a 48-frame budget goes from every frame
    /// missing to about half of them hitting. Half a cache beats none.
    /// </para>
    /// <para>
    /// It is the wrong policy for drawing, where the frames an artist keeps
    /// returning to are the ones they touched last — so it is a mode the
    /// caller turns on for the duration of a scan, not a replacement.
    /// </para>
    /// </remarks>
    public enum EvictionOrder
    {
        /// <summary>Least recently used. Right for drawing, where recency predicts reuse.</summary>
        LeastRecent,

        /// <summary>Most recently used. Right for a scan, where it predicts the opposite.</summary>
        MostRecent,
    }

    /// <summary>
    /// How to evict. Set <see cref="EvictionOrder.MostRecent"/> while playing,
    /// scrubbing or exporting, and back afterwards.
    /// </summary>
    public EvictionOrder Eviction { get; set; } = EvictionOrder.LeastRecent;

    /// <param name="Width">Document width this render was made at — B327 needs it
    /// to replay a stroke into the same coordinate space the entry was built in.</param>
    /// <param name="Height">Document height, likewise.</param>
    /// <param name="OutputScale">Surface pixels per document unit, likewise.</param>
    private readonly record struct Entry(
        string Key, string FrameId, SKBitmap Bmp, int Width, int Height, double OutputScale)
    {
        /// <summary>When it was last fetched or put in, on <see cref="PictureMemory.Clock"/> (Q221).</summary>
        public long Used { get; init; } = PictureMemory.Clock();

        /// <summary>The publish that last used it, or -1 (<see cref="BeginPublish"/>).</summary>
        public long Publish { get; init; } = -1;

        /// <summary>Which document it is a picture of (<see cref="ScopeSource"/>); 0 for none named.</summary>
        public long Scope { get; init; }

        /// <summary>
        /// The paper's corner this picture was rendered with (<see cref="Origin"/>).
        /// The region paths patch an entry in its own surface pixels, and a
        /// rectangle worked out for one corner is the wrong rectangle for another.
        /// </summary>
        public SKPointI Corner { get; init; }
    }

    private readonly Dictionary<string, LinkedListNode<Entry>> _map = [];
    private readonly LinkedList<Entry> _lru = [];

    /// <summary>Bytes of frame bitmaps currently held.</summary>
    public long CachedBytes { get; private set; }

    // ---- pinning: deferred disposal for bitmaps that have left the cache ----

    /// <summary>
    /// Bitmaps somebody is still reading, and the ones already evicted whose
    /// disposal is waiting on that.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The gate on B125 stage 2.</b> Compositing is about to stop happening
    /// on the UI thread: the view model will publish a <em>pass list</em> and the
    /// canvas will composite from it on the render thread. Every pass bitmap
    /// comes out of this cache, and <see cref="RemoveNode"/> disposes on
    /// eviction — so a cache eviction between publish and render would free
    /// pixels Skia is about to read.
    /// </para>
    /// <para>
    /// <b>That failure has already happened once here and it is worth naming.</b>
    /// B130 was exactly this shape one level up: a snapshot disposed while the
    /// compositor still held it, an access violation inside
    /// <c>sk_canvas_draw_image_rect</c>, and because it is a <em>native</em>
    /// crash the reporter's three managed channels never saw it — the log was
    /// empty and it presented as "Lightbox dies as soon as I touch anything".
    /// </para>
    /// <para>
    /// So a pinned bitmap is never disposed while it is pinned. Eviction still
    /// removes it from the cache immediately — the budget must still be
    /// enforceable — and the disposal is deferred to the last
    /// <see cref="Unpin"/>. This is the same protocol
    /// <c>CanvasControl._retired</c> already runs for the composed image, which
    /// is why it is the one to reuse rather than inventing a second.
    /// </para>
    /// <para>
    /// Counted rather than a flag: one bitmap can be in two published pass lists
    /// at once — the same cel exposed on two layers, or a publish overlapping
    /// the one before it — and a flag would free it on the first release while
    /// the second reader was still going.
    /// </para>
    /// </remarks>
    private readonly Dictionary<SKBitmap, int> _pins = [];

    private readonly HashSet<SKBitmap> _awaitingUnpin = [];

    /// <summary>
    /// Bytes held by bitmaps that have left the cache and cannot be freed yet.
    /// </summary>
    /// <remarks>
    /// Reported rather than hidden inside <see cref="CachedBytes"/>: they are
    /// not cache contents and counting them there would make the budget look
    /// breached, but they are real memory and a report that omitted them would
    /// understate what the application is holding.
    /// </remarks>
    public long AwaitingUnpinBytes { get; private set; }

    /// <summary>How many distinct bitmaps are pinned. For tests and the report.</summary>
    public int PinnedCount => _pins.Count;

    /// <summary>
    /// Hold a bitmap against disposal. Every call needs a matching
    /// <see cref="Unpin"/>; see the remarks on <see cref="_pins"/>.
    /// </summary>
    public void Pin(SKBitmap bmp)
    {
        _pins[bmp] = _pins.TryGetValue(bmp, out var n) ? n + 1 : 1;
    }

    /// <summary>
    /// Release one hold, disposing the bitmap if the cache has already let go of
    /// it and this was the last reader.
    /// </summary>
    public void Unpin(SKBitmap bmp)
    {
        if (!_pins.TryGetValue(bmp, out var n)) return;
        if (n > 1)
        {
            _pins[bmp] = n - 1;
            return;
        }

        _pins.Remove(bmp);
        if (!_awaitingUnpin.Remove(bmp)) return;

        // The cache gave this up while it was pinned; nobody is reading it now.
        AwaitingUnpinBytes -= BytesOf(bmp);
        bmp.Dispose();
    }

    /// <summary>
    /// Pin everything <see cref="Get"/> hands out until the returned hold is
    /// disposed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B392: a pin taken after the fetch is a pin taken too late.</b> A
    /// composite fetches several bitmaps in a row — a layer's masks, then the
    /// layer, then the next layer — and any of those fetches can evict one
    /// fetched a moment before. Under <see cref="EvictionOrder.MostRecent"/>,
    /// which playback turns on, the victim is the entry just behind the newest:
    /// exactly the previous fetch. The brush ring's colour sample built its
    /// layer list unpinned, so on a document over the budget every hover during
    /// playback composed freed pixels, and the owner lost work to the access
    /// violation twice in one morning.
    /// </para>
    /// <para>
    /// Pinning at each call site cannot close it, because one call can fetch
    /// several times: <c>LayerShapes.Resolve</c> fetches every mask of a layer
    /// in a loop before the caller sees any of them. So the pin is part of the
    /// fetch. Holds nest; each fetch is pinned by the innermost one, and the
    /// counted pins make a bitmap fetched twice safe to release twice.
    /// </para>
    /// </remarks>
    public FetchHold HoldFetches()
    {
        var hold = new FetchHold(this);
        _holds.Add(hold);
        return hold;
    }

    private readonly List<FetchHold> _holds = [];

    private SKBitmap Held(SKBitmap bmp)
    {
        if (_holds.Count > 0) _holds[^1].Add(bmp);
        return bmp;
    }

    /// <summary>The pins taken by one <see cref="HoldFetches"/>; dispose to release them.</summary>
    public sealed class FetchHold : IDisposable
    {
        private readonly FrameBitmapCache _cache;
        private readonly List<SKBitmap> _held = [];
        private bool _released;

        internal FetchHold(FrameBitmapCache cache) => _cache = cache;

        /// <summary>How many fetches this hold has pinned. For tests.</summary>
        public int Count => _held.Count;

        internal void Add(SKBitmap bmp)
        {
            _cache.Pin(bmp);
            _held.Add(bmp);
        }

        /// <summary>
        /// Move this hold's pins into <paramref name="holder"/>, which takes over
        /// releasing them with <see cref="Unpin"/>. For a caller whose pins have
        /// to outlive the scope the fetches happened in.
        /// </summary>
        public void HandOver(List<SKBitmap> holder)
        {
            holder.AddRange(_held);
            _held.Clear();
        }

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            _cache._holds.Remove(this);
            for (var i = 0; i < _held.Count; i++) _cache.Unpin(_held[i]);
            _held.Clear();
        }
    }

    /// <summary>
    /// Dispose now, or hand to <see cref="_awaitingUnpin"/> if somebody is
    /// reading it. The single place a cached bitmap is freed.
    /// </summary>
    private void DisposeOrDefer(SKBitmap bmp)
    {
        if (_pins.ContainsKey(bmp))
        {
            if (_awaitingUnpin.Add(bmp)) AwaitingUnpinBytes += BytesOf(bmp);
            return;
        }
        bmp.Dispose();
    }

    /// <summary>
    /// Free a bitmap the cache never owned through the same pin-aware
    /// deferral its own contents get.
    /// </summary>
    /// <remarks>
    /// For owners whose bitmaps ride in published pass lists —
    /// <see cref="LayerStackBake"/>'s baked segments. Every pass bitmap is
    /// pinned here at publish (owned or not; an unowned pin is just a
    /// dictionary entry the matching unpin removes), so this is the one place
    /// that already knows whether the render thread might still read it.
    /// Disposing directly instead is B130's crash with a different owner: the
    /// UI thread freeing pixels a deferred compose holds.
    /// </remarks>
    public void DisposeExternal(SKBitmap bmp) => DisposeOrDefer(bmp);

    /// <summary>
    /// Lookups served from memory, lookups that had to render, and entries
    /// thrown out — for the render report.
    /// </summary>
    /// <remarks>
    /// <b>A miss here is a full frame replayed from its stroke record</b>, which
    /// is the most expensive thing that can happen on a path that runs per
    /// frame. B152 turned on a claim about exactly this ratio and could not
    /// prove it, because the machine that showed the symptom is not the machine
    /// the suite runs on. These three numbers are how the next report answers it
    /// instead of narrowing it.
    /// </remarks>
    public long Hits { get; private set; }

    /// <inheritdoc cref="Hits"/>
    public long Misses { get; private set; }

    /// <summary>
    /// Times each miss's render for the performance lab (Q209), by frame id —
    /// the app installs it only while its perf log is on; null costs one check.
    /// </summary>
    public static Func<string, string, IDisposable?>? Measure { get; set; }

    private readonly List<(string FrameId, int Width, int Height, double Scale, int Cel, string Why)>
        _recentMisses = [];

    /// <summary>
    /// The last few lookups that had to render, and why (B332).
    /// </summary>
    /// <remarks>
    /// A miss costs a full frame rasterization on the calling thread — 797 ms
    /// measured, and 100% of a 4.9 second stall in the capture that confirmed
    /// it. The count alone cannot say whether the cause is an edit dropping the
    /// entry, a size or scale nobody asked for before, or a brush that samples
    /// the layers beneath and is deliberately never cached. Those are three
    /// different fixes.
    /// </remarks>
    public IReadOnlyList<(string FrameId, int Width, int Height, double Scale, int Cel, string Why)>
        RecentMisses => _recentMisses;

    /// <inheritdoc cref="Hits"/>
    public long Evictions { get; private set; }

    /// <summary>Forget the counters without touching the pixels.</summary>
    public void ResetCounters()
    {
        Hits = 0;
        Misses = 0;
        Evictions = 0;
    }

    public int CachedFrames => _lru.Count;

    /// <summary>
    /// A cached frame is identified by what was rendered AND how, not by the
    /// frame alone. Keying on the id by itself meant an editing render at 1x
    /// and an export render at 2x evicted each other on every access — each
    /// one re-materializing the frame the other had just built.
    /// </summary>
    /// <remarks>
    /// The cel index joins the key only when the frame places a symbol. A
    /// placement is the one thing that renders differently depending on where
    /// the cel sits — a placed cycle advances with the sequence — and every
    /// other frame in the application is the same picture at every index.
    /// Keying on it unconditionally would give a held drawing one cached
    /// bitmap per exposure, which is the cache doing the opposite of its job.
    /// </remarks>
    private string KeyOf(Frame frame, int width, int height, double outputScale, int celIndex)
    {
        var key = string.Create(
            CultureInfo.InvariantCulture,
            $"{frame.Id}|{width}x{height}@{outputScale:0.####}");
        // Which document, before anything else that varies (B483): two open
        // documents can hold drawings with the same id — a copy made from a
        // template keeps them — and since B362 both documents' pictures are
        // held at once. Without this they shared one bitmap.
        if (CurrentScope is var scope and not 0)
        {
            key = string.Create(CultureInfo.InvariantCulture, $"{key}~{scope}");
        }
        // Paper of the same size with a different corner is a different
        // picture: grown on the left and cropped on the right by the same
        // amount, the size is unchanged and every pixel has moved.
        var origin = Origin;
        if (origin != default)
        {
            key = string.Create(CultureInfo.InvariantCulture, $"{key}+{origin.X},{origin.Y}");
        }
        // A placed symbol and a rig-moved drawing share the same property: the
        // frame's pixels depend on where the playhead is, so the timeline
        // position joins the key. Everything else keys by id alone.
        //
        // Asked of the RIG INDEX rather than of the frame, because a drawing
        // on a rigged LAYER carries no weights of its own (Q90) — it would key
        // by id alone and every frame of the walk cycle would come back as
        // whichever pose rendered first.
        //
        // A group with an effect is the third (Q265): the effect's parameters
        // can be keyed, and are read at the cel being drawn.
        return frame.HasPlacements || Rig.IsPosed(frame) || StrokeGroupRenderer.DependsOnCel(frame.Strokes)
            ? string.Create(CultureInfo.InvariantCulture, $"{key}#{celIndex}")
            : key;
    }

    /// <summary>
    /// Which drawings the rig moves. Replaced by the owner when the document
    /// changes; <see cref="RigIndex.Empty"/> means "ask the frame", which is
    /// what every document that never rigged gets.
    /// </summary>
    /// <remarks>
    /// <b>Set this before the resolver, and replace both together.</b> They
    /// answer the same question — the index decides whether a frame's key
    /// carries the playhead, the resolver decides what it renders as — and a
    /// pair that disagree gives one pose a key that says "any position".
    /// </remarks>
    public RigIndex Rig { get; set; } = RigIndex.Empty;

    /// <summary>
    /// Where the paper's top-left corner sits in stroke coordinates, for every
    /// frame this cache renders (B409).
    /// </summary>
    /// <remarks>
    /// <para>
    /// On the cache rather than on each fetch, the way <see cref="Rig"/> is:
    /// it is a fact about the document the cache is rendering, there are two
    /// dozen places that fetch, and one of them forgetting it would put one
    /// layer in the wrong place on a grown document and nowhere else.
    /// </para>
    /// <para>
    /// It joins the key only when it is not zero, so a document nobody has
    /// resized keys — and renders — exactly as it always did.
    /// </para>
    /// </remarks>
    public SKPointI Origin
    {
        get => OriginSource?.Invoke() ?? _origin;
        set
        {
            // A cache that follows a document is not also told. Agreeing with
            // it is harmless — an export handed the live cache says the same
            // corner the document does. Disagreeing is a second document being
            // rendered through the first one's cache, and it is refused here
            // rather than drawn in the wrong place.
            if (OriginSource is { } source && source() != value)
            {
                throw new InvalidOperationException(
                    "This cache takes its origin from its owner; it cannot be given another.");
            }
            _origin = value;
        }
    }

    private SKPointI _origin;

    /// <summary>
    /// Asks the owner for the origin at every fetch, for an owner whose
    /// document can change under it: a resize, a crop, the undo of either, a
    /// switch of tab. A cache that had to be told would be told by most of
    /// those and not by the one somebody adds next.
    /// </summary>
    public Func<SKPointI>? OriginSource { get; set; }

    /// <summary>
    /// Asks the owner which document is being rendered — any object that stays
    /// the same for one document and differs between two, compared by
    /// reference. Null keys by drawing alone, as a cache serving one document
    /// always has.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B483.</b> A drawing's id is unique within its document, not across
    /// documents: <c>DocJson.Clone</c> keeps ids, so a document made from a
    /// template, a duplicated project document and the same file opened twice
    /// all share them. B362 made the cache keep every open document's pictures
    /// across a tab switch, and from then on two such tabs read and wrote one
    /// bitmap — a stroke drawn on the copy showed on the original, whose record
    /// does not hold it.
    /// </para>
    /// <para>
    /// Asked at every fetch for <see cref="OriginSource"/>'s reason: a tab switch
    /// changes it, and a cache that had to be told would be told by the switch
    /// and not by whatever swaps the document next.
    /// </para>
    /// <para>
    /// What is scoped and what is not follows from which way a mistake goes.
    /// Fetches, stores and the in-place repairs (<see cref="RepaintRegion"/>,
    /// <see cref="EntriesFor"/>) are scoped, because each one reads or writes
    /// pixels on behalf of this document's record. <see cref="Invalidate"/> and
    /// <see cref="Holds(string)"/> are not: dropping another document's picture
    /// of a drawing with the same id costs one render, and B102 relies on
    /// invalidating a document nobody is looking at.
    /// </para>
    /// </remarks>
    public Func<object?>? ScopeSource { get; set; }

    /// <summary>A number per scope object, so a key can name one without holding it.</summary>
    private static readonly ConditionalWeakTable<object, StrongBox<long>> ScopeIds = new();

    private static long _lastScopeId;

    /// <summary>The current document's number, or 0 when <see cref="ScopeSource"/> names none.</summary>
    private long CurrentScope =>
        ScopeSource?.Invoke() is { } owner
            ? ScopeIds.GetValue(owner, _ => new StrongBox<long>(Interlocked.Increment(ref _lastScopeId))).Value
            : 0;

    /// <summary>
    /// Turns a frame into what a render at a timeline position should see —
    /// the live rig's one hook. Set by the view model to
    /// <c>Skinning.PoseFrameForRender</c>; null renders every frame as
    /// recorded, which is also what any frame without bound strokes gets.
    /// </summary>
    /// <remarks>
    /// Consulted only on a miss, so a cache hit costs a rigged document
    /// nothing extra — and the resolver's output is rendered, never stored or
    /// keyed, so the transient posed frame can never leak into the record.
    /// Pose and weight edits must invalidate the affected frames; the key
    /// cannot see them.
    /// </remarks>
    public Func<Frame, int, Frame>? PoseResolver { get; set; }

    /// <summary>
    /// This frame's raster checkpoint, if it still describes the drawing — the
    /// one hook that lets a cache miss start from stored pixels instead of
    /// replaying ten thousand strokes (B30). Set by the view model to
    /// <c>FrameCheckpoints.Usable</c> against the open document; null replays
    /// the record, which is what every other caller of the rasterizer does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A delegate rather than a document reference</b>, for the reason
    /// <see cref="PoseResolver"/> is one: this cache holds pixels and knows
    /// nothing about which document they came from, and giving it one would make
    /// every test that renders a frame construct a document first. The view model
    /// owns the document; the cache asks a question.
    /// </para>
    /// <para>
    /// <b>Consulted only on a miss</b>, so a hit costs nothing, and the answer is
    /// rendered rather than stored — the entry that comes back is an ordinary
    /// cached bitmap that no longer refers to the checkpoint at all.
    /// </para>
    /// </remarks>
    public Func<Frame, StrokeCheckpoint?>? CheckpointResolver { get; set; }

    /// <param name="celIndex">
    /// Where on the timeline this cel is being shown. Only matters to a frame
    /// that places a symbol; see <see cref="KeyOf"/>.
    /// </param>
    /// <param name="backdrop">
    /// What is beneath this layer, for strokes that sample all of them. A frame
    /// holding a <see cref="SampleSource.AllLayersLive"/> stroke is rendered
    /// and <b>not stored</b>: what is underneath may have changed since, and
    /// there is no key that can say so without the cache learning the whole
    /// layer stack. That re-render is the price Q6 named for choosing Live, and
    /// it is the reason Baked exists beside it.
    /// </param>
    public SKBitmap Get(
        Frame frame, int width, int height, double outputScale = 1.0, int celIndex = 0,
        SKBitmap? backdrop = null,
        // **B332: who asked.** A miss is a whole-frame render on the calling
        // thread — 797 ms measured — and the capture that proved it could say
        // the size and the frame but not the caller. Two rounds of grepping for
        // "who asks at 960x540" is what this one defaulted parameter replaces,
        // and the compiler fills it in at every call site for free.
        [System.Runtime.CompilerServices.CallerMemberName] string asker = "")
    {
        // Dropped rather than returned uncached: every caller treats what comes
        // back as pixels the cache owns and none of them dispose it, so handing
        // out an unowned bitmap here would leak one per repaint. Invalidating
        // first guarantees the miss, and the entry is then owned and evicted
        // like any other.
        if (SamplesLive(frame)) Invalidate(frame.Id);
        var key = KeyOf(frame, width, height, outputScale, celIndex);
        if (_map.TryGetValue(key, out var node))
        {
            Hits++;
            _lru.Remove(node);
            node.Value = node.Value with { Used = PictureMemory.Clock(), Publish = Stamp(node.Value.Publish) };
            _lru.AddFirst(node);
            return Held(node.Value.Bmp);
        }

        Misses++;
        using var timed = Measure?.Invoke("raster.miss", frame.Id);
        // **B332: a miss is 797 ms of whole-frame render on this thread, so the
        // report has to be able to say WHICH lookup paid it.** The counters said
        // five misses in a session and nothing about what they were for; the
        // first guess (a committed stroke dropping the frame) turned out to be
        // wrong, and there was no way to tell from the file. Kept as a short
        // ring rather than a log: the last few are what a capture needs and an
        // unbounded list during a stroke is the shape of cost this whole entry
        // is about.
        if (_recentMisses.Count >= 8) _recentMisses.RemoveAt(0);
        _recentMisses.Add((
            frame.Id,
            width,
            height,
            outputScale,
            celIndex,
            SamplesLive(frame)
                ? $"asked by {asker} — samples all layers live, never cached by design"
                : $"asked by {asker}"));
        var source = PoseResolver?.Invoke(frame, celIndex) ?? frame;
        // Asked of the frame as recorded, never of a posed copy: a pose is a
        // transient render of the drawing and the checkpoint answers to what is
        // in the document. `FrameCheckpoints.CanCheckpoint` refuses bound frames
        // outright, so in practice a posed frame has no checkpoint to find — this
        // keeps that true by construction rather than by coincidence.
        var checkpoint = ReferenceEquals(source, frame) ? CheckpointResolver?.Invoke(frame) : null;
        var bmp = Render(source, width, height, outputScale, celIndex, backdrop, checkpoint);
        var newNode = _lru.AddFirst(new Entry(key, frame.Id, bmp, width, height, outputScale) { Publish = Stamp(-1), Scope = CurrentScope, Corner = Origin });
        _map[key] = newNode;
        CachedBytes += BytesOf(bmp);

        // Held before the trim, so the trim's choice of victim cannot matter.
        Held(bmp);
        Evict();
        return bmp;
    }

    /// <summary>Whether anything on this frame reads the layers beneath it, live.</summary>
    private static bool SamplesLive(Frame frame) =>
        frame is Frame p && StrokeGroupRenderer.SamplesLive(p.Strokes);

    /// <summary>
    /// Whether a render of this frame at this exact size and scale is already
    /// held — the question a prewarmer asks before spending a thread on it.
    /// </summary>
    public bool Holds(Frame frame, int width, int height, double outputScale, int celIndex) =>
        _map.ContainsKey(KeyOf(frame, width, height, outputScale, celIndex));

    /// <summary>
    /// Whether this frame can be stored at all. False for a frame that samples
    /// the layers beneath it live: <see cref="Get"/> deliberately drops those,
    /// so rendering one ahead of time would be work thrown away twice.
    /// </summary>
    public static bool CanCache(Frame frame) => !SamplesLive(frame);

    /// <summary>
    /// Rasterize a frame without touching the cache, so it can be done on a
    /// background thread and handed back through <see cref="InsertWarm"/>.
    /// </summary>
    /// <remarks>
    /// <b>Safe off the UI thread because rendering is a pure function of the
    /// stroke record</b> — invariant 2 forbids an RNG anywhere in it, so the
    /// same strokes produce the same pixels on any thread, in any order, at any
    /// time. That is not a happy accident of this cache; it is the property the
    /// whole document model is built on, and it is what makes prewarming a
    /// scheduling change rather than a rendering one. The registries a stroke
    /// resolves against (tips, textures, clip regions) are
    /// <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey,TValue}"/>,
    /// so reads race with nothing.
    /// </remarks>
    /// <param name="origin">
    /// The paper's corner (B409). Passed rather than read from a cache because
    /// this runs with no cache in hand, possibly on another thread; the caller
    /// reads <see cref="Origin"/> on the thread that owns the document and
    /// hands the value over.
    /// <para>
    /// <b>Required, with no default</b>, because a default of zero is the bug
    /// rather than a convenience: a render made without it and then inserted
    /// is filed under the key of the paper as it is now, so a grown document
    /// shows that drawing where the paper used to put it. The parallel stills
    /// render did exactly that, and resize canvas looked as if the anchor did
    /// nothing. A caller that really means unmoved paper says so.
    /// </para>
    /// </param>
    public static SKBitmap RenderDetached(
        Frame frame, int width, int height, SKPointI origin, double outputScale = 1.0,
        int celIndex = 0) =>
        FrameRasterizer.Materialize(frame, width, height, outputScale, celIndex, backdrop: null, origin: origin);

    /// <summary>
    /// Take ownership of a bitmap rendered elsewhere, or refuse it. False means
    /// the caller still owns it and must dispose it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two rules, and both exist because speculative work must never cost
    /// real work.</b>
    /// </para>
    /// <para>
    /// <b>It never evicts.</b> An ordinary <see cref="Get"/> miss may throw
    /// something out to make room, because the caller needs the frame it asked
    /// for. A prewarm needs nothing — so if it does not fit, it is dropped. The
    /// alternative is worse than useless during playback: eviction is
    /// <see cref="EvictionOrder.MostRecent"/> there, whose victim is the
    /// neighbour of the newest entry, so a warm that evicted would throw out the
    /// frame currently on screen to make room for one that is not.
    /// </para>
    /// <para>
    /// <b>It enters at the tail, not the head.</b> The head is where
    /// <see cref="Get"/> puts what was just used, and under
    /// <see cref="EvictionOrder.MostRecent"/> the victim is chosen from there.
    /// A warm at the head would displace the playhead's own frame into the line
    /// of fire on the very next miss.
    /// </para>
    /// </remarks>
    public bool InsertWarm(
        Frame frame, int width, int height, double outputScale, int celIndex, SKBitmap bmp)
    {
        if (!CanCache(frame)) return false;
        var key = KeyOf(frame, width, height, outputScale, celIndex);
        if (_map.ContainsKey(key)) return false;

        var bytes = BytesOf(bmp);
        if (_lru.Count >= MaxFrames || CachedBytes + bytes > ByteBudget) return false;

        var node = _lru.AddLast(new Entry(key, frame.Id, bmp, width, height, outputScale) { Scope = CurrentScope, Corner = Origin });
        _map[key] = node;
        CachedBytes += bytes;
        return true;
    }

    /// <summary>
    /// A frame rendered off the UI thread that the screen wants <em>now</em> —
    /// taken in the way a miss is, evicting the least recently used to make room.
    /// </summary>
    /// <remarks>
    /// <see cref="InsertWarm"/> never evicts, because a guess must not push out
    /// a frame in use. That is right for a guess and wrong for the stills the
    /// paused picture is about to draw: once the cache held its count of pictures every
    /// such warm was refused, the idle warm asked for them again on every drain
    /// — 1,009 renders in two minutes on eight cores after one Stop (B408) — and
    /// Stop's tile hold, which waits for them, never ended. These are not a
    /// guess; the publish would fetch them, and evict, anyway.
    /// </remarks>
    public bool InsertWanted(
        Frame frame, int width, int height, double outputScale, int celIndex, SKBitmap bmp)
    {
        if (!CanCache(frame)) return false;
        var key = KeyOf(frame, width, height, outputScale, celIndex);
        if (_map.ContainsKey(key)) return false;

        // At the most-recent end, as a fetch would put it: eviction takes from
        // the far end, and never the only entry, so this one stays.
        // Inside a publish it is the frame on screen, as a fetch would be.
        var node = _lru.AddFirst(new Entry(key, frame.Id, bmp, width, height, outputScale) { Publish = Stamp(-1), Scope = CurrentScope, Corner = Origin });
        _map[key] = node;
        CachedBytes += BytesOf(bmp);
        Evict();
        return true;
    }

    private SKBitmap Render(
        Frame frame, int width, int height, double outputScale, int celIndex, SKBitmap? backdrop,
        StrokeCheckpoint? checkpoint = null) =>
        // Baseline-then-strokes, in one call. The vector arm used to skip
        // straight to `Rasterize` because a `VectorFrame` had no baseline to
        // consider; `Materialize` treats an absent one as nothing to draw.
        FrameRasterizer.Materialize(
            frame, width, height, outputScale, celIndex, backdrop, checkpoint, Origin);

    /// <summary>
    /// The byte budget wins. It used to be gated behind the frame floor, so at
    /// a scene wide enough for a camera pan — 12000x2160 is ~104 MB a frame —
    /// six frames came to 622 MB against a 512 MB budget with no way down, and
    /// the budget silently meant nothing. Holding fewer frames than onion skin
    /// would like is a slower redraw; ignoring the budget is an out-of-memory.
    /// The preference still applies wherever the budget can afford it.
    /// </summary>
    private void Evict()
    {
        while (_lru.Count > MaxFrames && Victim() is { } a) RemoveNode(a);
        while (_lru.Count > MinFrames && CachedBytes > ByteBudget && Victim() is { } b) RemoveNode(b);
        // Still over after honouring the preference: the document is big
        // enough that the preference itself is what does not fit.
        while (_lru.Count > 1 && CachedBytes > ByteBudget && Victim() is { } c) RemoveNode(c);
    }

    /// <summary>
    /// Under MostRecent this is the node just inserted's neighbour rather
    /// than the node itself: evicting what was only this moment put in
    /// would make the cache a no-op on the very frame being shown.
    /// </summary>
    private LinkedListNode<Entry>? Victim()
    {
        if (Eviction == EvictionOrder.LeastRecent)
        {
            for (var n = _lru.Last; n is not null; n = n.Previous)
            {
                if (!Protected(n.Value)) return n;
            }
            return null;
        }
        for (var n = _lru.First?.Next ?? _lru.First; n is not null; n = n.Next)
        {
            if (!Protected(n.Value)) return n;
        }
        return null;
    }

    /// <summary>
    /// Evict now, as the arrival of <paramref name="incoming"/> bytes would,
    /// so that a batch rendered off the UI thread lands in room rather than on
    /// top of a full cache. The frame on screen stays, as it does for any
    /// eviction.
    /// </summary>
    /// <remarks>
    /// A batch is sized by the budget, and every render in it is in hand before
    /// any is taken in. Without this the cache held its old contents and the
    /// whole batch at once — up to twice the budget, several GB on a 30-layer
    /// document once the count cap stopped binding (B440; the leak review).
    /// </remarks>
    public void MakeRoom(long incoming)
    {
        while (_lru.Count > 0 && CachedBytes + incoming > ByteBudget && Victim() is { } v) RemoveNode(v);
    }

    private static long BytesOf(SKBitmap bmp) => bmp.Width * (long)bmp.Height * 4;

    /// <summary>
    /// Drop every render of a frame. A frame can be cached at more than one
    /// size or scale at once, and a stroke invalidates all of them.
    /// </summary>
    /// <summary>Whether any render of this frame is currently held.</summary>
    /// <remarks>
    /// Exists for B102's regression test, which has to assert that a document
    /// the artist is *not* looking at was invalidated. Reading pixels instead
    /// would also pass on a build that repainted everything unconditionally,
    /// which is the cost the targeted invalidation exists to avoid.
    /// </remarks>
    public bool Holds(string frameId)
    {
        for (var node = _lru.First; node is not null; node = node.Next)
        {
            if (node.Value.FrameId == frameId) return true;
        }
        return false;
    }

    /// <summary>
    /// Rebuild one rectangle of every held render of <paramref name="frame"/>,
    /// instead of throwing them away. Returns whether that was possible; false
    /// means the caller should <see cref="Invalidate(string)"/> as before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>B327.</b> Undo dropped the frame's bitmap, so the next publish stamped
    /// every stroke on it again — 3 092 ms per Ctrl+Z at 1 600 strokes. This
    /// patches the reverted mark's footprint instead, which is what committing
    /// the mark cost in the first place.
    /// </para>
    /// <para>
    /// <b>A posed frame is refused here rather than inside the rasterizer,</b>
    /// because the reason is the cache's own: <see cref="PoseResolver"/> means
    /// the pixels held under this id were rendered from a <em>substitute</em>
    /// frame, so replaying this one's strokes into them would mix two drawings.
    /// </para>
    /// <para>
    /// <b>An entry that cannot be patched is dropped, never left half-done.</b>
    /// <c>FrameRasterizer.RepaintRegion</c> makes every refusal before it paints
    /// anything, so a false there means that bitmap is untouched and removing it
    /// is exactly today's behaviour for it.
    /// </para>
    /// </remarks>
    /// <param name="region">
    /// The rectangle to rebuild, in the document's pixels at 1x: stroke
    /// coordinates moved by the paper's corner (<see cref="Origin"/>), which on
    /// paper nobody has grown on its left or top is the same thing.
    /// </param>
    public bool RepaintRegion(Frame frame, SKRectI region)
    {
        if (Rig.IsPosed(frame)) return false;
        if (!FrameRasterizer.CanRepaintRegion(frame)) return false;

        var patched = false;
        var scope = CurrentScope;
        var corner = Origin;
        var node = _lru.First;
        while (node is not null)
        {
            var next = node.Next;
            var entry = node.Value;
            // This document's renderings only (B483): another document's drawing
            // with the same id has its own record, and replaying this one's into
            // it is how an undo on a copy erased the original's mark.
            if (entry.FrameId == frame.Id && entry.Scope == scope)
            {
                var target = Clamped(region, entry.OutputScale, entry.Bmp.Width, entry.Bmp.Height);
                // The region is in the surface pixels of the paper as it is now. A
                // picture made for another corner is stale for this edit, and its
                // rectangle would be somewhere else: dropped, never patched.
                if (entry.Corner == corner && FrameRasterizer.RepaintRegion(
                        entry.Bmp, frame, target, entry.Width, entry.Height, entry.OutputScale,
                        origin: corner))
                {
                    patched = true;
                }
                else
                {
                    RemoveNode(node);
                }
            }
            node = next;
        }
        return patched;
    }

    /// <summary>
    /// Every cached rendering of one drawing, in the order the LRU holds them.
    /// </summary>
    /// <remarks>
    /// <b>The same set <see cref="RepaintRegion"/> loops, exposed so that
    /// <see cref="MarkSnapshot"/> saves and restores exactly what the replay
    /// would have rebuilt.</b> There can be more than one — an editing render at
    /// 1x and an export at 2x are separate entries under the same frame id — and
    /// a snapshot that covered only the first would leave the two disagreeing
    /// about a drawing the record describes once.
    /// </remarks>
    internal List<(string Key, SKBitmap Bmp, double OutputScale)> EntriesFor(string frameId)
    {
        var found = new List<(string, SKBitmap, double)>();
        var scope = CurrentScope;
        var corner = Origin;
        for (var node = _lru.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            // The same set RepaintRegion patches, so scoped the same way (B483),
            // and at the same corner: a snapshot's rectangle is in this paper's pixels.
            if (entry.FrameId == frameId && entry.Scope == scope && entry.Corner == corner)
            {
                found.Add((entry.Key, entry.Bmp, entry.OutputScale));
            }
        }
        return found;
    }

    /// <summary>
    /// <inheritdoc cref="Clamped" path="/summary"/>
    /// </summary>
    /// <remarks>
    /// <b>Shared with <see cref="MarkSnapshot"/> on purpose.</b> The rectangle a
    /// snapshot saves and the rectangle an undo writes back have to be the same
    /// one, and the cheapest way to guarantee that is for both to be this
    /// function rather than two readings of the same rule.
    /// </remarks>
    internal static SKRectI ClampedRegion(SKRectI region, double outputScale, int width, int height)
        => Clamped(region, outputScale, width, height);

    /// <summary>A document-space rectangle as surface pixels inside the bitmap.</summary>
    /// <remarks>
    /// Outward to whole pixels before clamping — a mark that covers part of a
    /// pixel dirties all of it, and rounding inward would leave a hairline of the
    /// old drawing along the edge of the repaint.
    /// </remarks>
    private static SKRectI Clamped(SKRectI region, double outputScale, int width, int height)
    {
        var scaled = outputScale == 1.0
            ? region
            : new SKRectI(
                (int)Math.Floor(region.Left * outputScale),
                (int)Math.Floor(region.Top * outputScale),
                (int)Math.Ceiling(region.Right * outputScale),
                (int)Math.Ceiling(region.Bottom * outputScale));

        var left = Math.Clamp(scaled.Left, 0, width);
        var top = Math.Clamp(scaled.Top, 0, height);
        var right = Math.Clamp(scaled.Right, 0, width);
        var bottom = Math.Clamp(scaled.Bottom, 0, height);
        return new SKRectI(left, top, right, bottom);
    }

    /// <summary>
    /// Drop every picture held for one document — what <see cref="ScopeSource"/>
    /// answered while it was being rendered.
    /// </summary>
    /// <remarks>
    /// For a document that has been closed (B483's review). Its pictures can no
    /// longer be found — no live owner answers with that object again — but they
    /// would still count against <see cref="ByteBudget"/> until the LRU reached
    /// them, pushing out pictures somebody can still use.
    /// </remarks>
    public void ForgetScope(object owner)
    {
        if (!ScopeIds.TryGetValue(owner, out var id)) return;
        for (var node = _lru.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Scope == id.Value) RemoveNode(node);
            node = next;
        }
    }

    public void Invalidate(string frameId)
    {
        var node = _lru.First;
        while (node is not null)
        {
            var next = node.Next;
            if (node.Value.FrameId == frameId) RemoveNode(node);
            node = next;
        }
    }

    /// <summary>
    /// Drop everything except the frames named in <paramref name="keep"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>For a document swap, where a wholesale clear was throwing away work
    /// that was still valid.</b> Entries are keyed by frame identity, so the
    /// frames of the document being switched *to* are as good after the swap as
    /// before it — the wholesale clear rebuilt them anyway, measured at
    /// 4,147,200 bytes per crossing at 1080p, on the thread that switched.
    /// </para>
    /// <para>
    /// Nothing is unbounded by this: <see cref="ByteBudget"/> and the LRU below
    /// already decide how much may be held, and they do not care which document
    /// an entry came from. What changes is only which entries get the chance to
    /// be evicted on their merits rather than dropped on a schedule.
    /// </para>
    /// </remarks>
    public void ClearExcept(IReadOnlySet<string> keep)
    {
        for (var node = _lru.First; node is not null;)
        {
            var next = node.Next;
            if (!keep.Contains(node.Value.FrameId)) RemoveNode(node);
            node = next;
        }
    }

    /// <summary>
    /// A publish is starting: what it fetches is the frame on screen, and is not
    /// evicted to make room for the rest of it (<see cref="Protected"/>) — until
    /// the next publish begins.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Found by the lab on a large document</b> (2026-10-09): 30 layers at 4K
    /// with onion ghosts need ~3 GB for one frame, more than the byte budget, so
    /// each publish evicted the drawings it had just made and rendered them
    /// again — 542 renders of 203 drawings and 204 s of UI time in the flip test.
    /// </para>
    /// <para>
    /// <b>The overshoot is one frame's worth</b>, and the rest of the cache still
    /// answers to the budget. Only the most recent publish is protected: also
    /// protecting the one before let playback, a publish per tick, hold two
    /// frames past the budget — about 6 GB at 4K with 30 layers and ghosts (the
    /// leak review). The end of a publish evicts, so a frame the playhead has
    /// left goes back under the budget at once; the start does not, or a
    /// republish of the same frame would evict its own stills before fetching
    /// them. Only fetches inside a publish are protected: an export or a
    /// background render that walks the document never is, or it would hold every
    /// frame it touched.
    /// </para>
    /// <para>
    /// <b>Nests.</b> A publish inside a publish is part of it: it neither starts a
    /// new frame on screen nor ends the outer one's protection.
    /// </para>
    /// </remarks>
    public void BeginPublish() => BeginPublish(null, 0, 0);

    /// <summary>
    /// A publish is starting, and these are the stills the frame on screen
    /// draws. They are held from the start, not only once fetched: a republish
    /// with one changed drawing otherwise evicted the stills it had not fetched
    /// yet, each of those then missed and evicted the next, and an over-budget
    /// frame rendered nearly whole again (the leak review, 2026-10-09).
    /// </summary>
    public void BeginPublish(IEnumerable<(Frame Frame, int Cel)>? onScreen, int width, int height)
    {
        if (_publishDepth++ > 0) return;
        _publish++;
        // The same list again (a stroke's publishes): the same keys.
        if (onScreen is not null && ReferenceEquals(onScreen, _onScreenSource)) return;
        _onScreenSource = onScreen;
        _onScreen = onScreen is null
            ? null
            : onScreen.Select(s => KeyOf(s.Frame, width, height, 1.0, s.Cel)).ToHashSet();
    }

    /// <summary>The publish has composed; fetches after this are not the frame on screen.</summary>
    public void EndPublish()
    {
        if (_publishDepth == 0 || --_publishDepth > 0) return;
        Evict();
    }

    /// <summary><see cref="BeginPublish"/> now, <see cref="EndPublish"/> when disposed, on every path out.</summary>
    public PublishScope Publishing() => Publishing(null, 0, 0);

    /// <summary><see cref="BeginPublish(IEnumerable{ValueTuple{Frame, int}}?, int, int)"/> now, <see cref="EndPublish"/> when disposed.</summary>
    public PublishScope Publishing(IEnumerable<(Frame Frame, int Cel)>? onScreen, int width, int height)
    {
        BeginPublish(onScreen, width, height);
        return new PublishScope(this);
    }

    public readonly struct PublishScope(FrameBitmapCache cache) : IDisposable
    {
        public void Dispose() => cache.EndPublish();
    }

    private long _publish;
    private int _publishDepth;
    private HashSet<string>? _onScreen;
    private object? _onScreenSource;

    private long Stamp(long previous) => _publishDepth > 0 ? _publish : previous;

    /// <summary>Used by the most recent publish, or named by it: the frame on screen, which eviction leaves alone.</summary>
    private bool Protected(Entry e) =>
        _publish > 0 && (e.Publish == _publish || _onScreen?.Contains(e.Key) == true);

    public void Clear()
    {
        // Deferring here too, not just on eviction: closing a document while a
        // published pass list is still in flight is the same use-after-free with
        // a different trigger, and the more likely one — a document close tears
        // the cache down in one go.
        foreach (var entry in _lru) DisposeOrDefer(entry.Bmp);
        _lru.Clear();
        _map.Clear();
        CachedBytes = 0;
    }

    private void RemoveNode(LinkedListNode<Entry> node)
    {
        Evictions++;
        _map.Remove(node.Value.Key);
        _lru.Remove(node);
        CachedBytes -= BytesOf(node.Value.Bmp);
        DisposeOrDefer(node.Value.Bmp);
    }

    // ---- the overall limit (Q221) -----------------------------------------------

    long IPictureStore.Bytes => CachedBytes;

    /// <summary>
    /// The least recently used frame that may go: not pinned (a pinned bitmap
    /// leaving frees nothing until the render thread lets go), and never below
    /// the cache's own floor.
    /// </summary>
    long? IPictureStore.OldestEvictable => OldestEvictableNode()?.Value.Used;

    long IPictureStore.EvictOldest()
    {
        if (OldestEvictableNode() is not { } node) return 0;
        var bytes = BytesOf(node.Value.Bmp);
        RemoveNode(node);
        return bytes;
    }

    private LinkedListNode<Entry>? OldestEvictableNode()
    {
        if (_lru.Count <= MinFrames) return null;
        for (var node = _lru.Last; node is not null; node = node.Previous)
        {
            if (!_pins.ContainsKey(node.Value.Bmp) && !Protected(node.Value)) return node;
        }
        return null;
    }

    public void Dispose() => Clear();
}
