using Hohoema.Models.Player;
using Hohoema.Models.Player.Comment;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Numerics;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Foundation.Metadata;
using Windows.Graphics.Display;
using Windows.Graphics.DirectX;
using Windows.Media.Playback;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace Hohoema.Views.Player._CommentRenderer;

public sealed partial class CommentRendererWin2D : UserControl
{
    private const float BaseCommentSizeRatioByCanvasHeight = 1.0f / 15.0f;
    private const float CommentVerticalMarginRatio = 0.35f;
    private const int BottomCommentMargin = 16;
    private const float TextBGOffsetBias = 0.15f;
    private const float TextOutlineWidthRatio = 0.1f;
    private const float BackgroundTextOpacity = 0.5f;
    private const double RenderIntervalToleranceMilliseconds = 1.0;

    public CommentRendererWin2D()
    {
        CreateTextImageAction = CreateTextImageAsOutline;
        InitializeComponent();

        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        Loaded += CommentRenderer_Loaded;
        Unloaded += CommentRenderer_Unloaded;
    }

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly List<RenderItem> _activeComments = new();
    private readonly List<RenderItem> _regularComments = new();
    private readonly List<RenderItem> _elevatedOwnerComments = new();
    private readonly SortedSet<PendingComment> _pendingComments = new(PendingCommentComparer.Instance);
    private readonly Dictionary<IComment, PendingComment> _pendingCommentLookup = new();
    private readonly Dictionary<IComment, RenderItem> _commentToRenderItem = new();
    private readonly List<RenderItem?> _previousStreamCommentsByLine = new();
    private readonly List<RenderItem?> _previousTopCommentsByLine = new();
    private readonly List<RenderItem?> _previousBottomCommentsByLine = new();
    private readonly Dictionary<Color, Color> _shadowColorCache = new();
    private CanvasTextFormat? _commentTextFormat;
    private CanvasDevice? _canvasDevice;
    private CanvasSwapChain? _canvasSwapChain;
    private float _canvasDpi;
    private bool _commentTextImagesNeedRecreation;

    private bool _isLoaded;
    private bool _isRenderingSubscribed;
    private bool _isUpdating;
    private long _visibilityChangedToken;
    private long _lastRenderTimestamp;
    private long _pendingCommentSequence;
    private TimeSpan _previousPosition;
    private MediaPlaybackState? _previousPlaybackState;
    private MediaPlaybackSession? _videoPositionSession;
    private TimeSpan _videoPosition;
    private TimeSpan _lastPlaybackSessionPosition;
    private long _videoPositionTimestamp;
    private MediaPlaybackState _videoPositionPlaybackState;
    private double _videoPositionPlaybackRate;
    private bool _hasVideoPosition;
    private float? _commentBaseScale;

    public static readonly DependencyProperty CommentDefaultColorProperty =
        DependencyProperty.Register(nameof(CommentDefaultColor), typeof(Color), typeof(CommentRendererWin2D), new PropertyMetadata(Colors.WhiteSmoke, OnRenderingSettingsChanged));

    public Color CommentDefaultColor
    {
        get => (Color)GetValue(CommentDefaultColorProperty);
        set => SetValue(CommentDefaultColorProperty, value);
    }

    public static readonly DependencyProperty SelectedCommentOutlineColorProperty =
        DependencyProperty.Register(nameof(SelectedCommentOutlineColor), typeof(Color), typeof(CommentRendererWin2D), new PropertyMetadata(Colors.LightGray));

    public Color SelectedCommentOutlineColor
    {
        get => (Color)GetValue(SelectedCommentOutlineColorProperty);
        set => SetValue(SelectedCommentOutlineColorProperty, value);
    }

    public static readonly DependencyProperty TextRenderModeProperty =
        DependencyProperty.Register(nameof(TextRenderMode), typeof(CommentTextRenderMode), typeof(CommentRendererWin2D), new PropertyMetadata(CommentTextRenderMode.Outline, OnTextRenderModeChanged));

    public CommentTextRenderMode TextRenderMode
    {
        get => (CommentTextRenderMode)GetValue(TextRenderModeProperty);
        set => SetValue(TextRenderModeProperty, value);
    }

    private Action<RenderItem, CanvasTextLayout, ICanvasResourceCreatorWithDpi> CreateTextImageAction { get; set; }

    public static readonly DependencyProperty CommentSizeScaleProperty =
        DependencyProperty.Register(nameof(CommentSizeScale), typeof(double), typeof(CommentRendererWin2D), new PropertyMetadata(1.0, OnRenderingSettingsChanged));

    public double CommentSizeScale
    {
        get => (double)GetValue(CommentSizeScaleProperty);
        set => SetValue(CommentSizeScaleProperty, value);
    }

    public static readonly DependencyProperty MediaPlayerProperty =
        DependencyProperty.Register(nameof(MediaPlayer), typeof(MediaPlayer), typeof(CommentRendererWin2D), new PropertyMetadata(null, OnMediaPlayerChanged));

    public MediaPlayer? MediaPlayer
    {
        get => (MediaPlayer?)GetValue(MediaPlayerProperty);
        set => SetValue(MediaPlayerProperty, value);
    }

    public static readonly DependencyProperty DefaultDisplayDurationProperty =
        DependencyProperty.Register(nameof(DefaultDisplayDuration), typeof(TimeSpan), typeof(CommentRendererWin2D), new PropertyMetadata(TimeSpan.FromSeconds(4), OnRenderingSettingsChanged));

    public TimeSpan DefaultDisplayDuration
    {
        get => (TimeSpan)GetValue(DefaultDisplayDurationProperty);
        set => SetValue(DefaultDisplayDurationProperty, value);
    }

    public static readonly DependencyProperty CommentUpdateFrequencyHzProperty =
        DependencyProperty.Register(nameof(CommentUpdateFrequencyHz), typeof(double), typeof(CommentRendererWin2D), new PropertyMetadata((double)PlayerSettings.DefaultCommentUpdateFrequencyHz, OnCommentUpdateFrequencyChanged));

    public double CommentUpdateFrequencyHz
    {
        get => (double)GetValue(CommentUpdateFrequencyHzProperty);
        set => SetValue(CommentUpdateFrequencyHzProperty, value);
    }

    public static readonly DependencyProperty CommentsProperty =
        DependencyProperty.Register(nameof(Comments), typeof(IEnumerable), typeof(CommentRendererWin2D), new PropertyMetadata(null, OnCommentsChanged));

    public IEnumerable? Comments
    {
        get => (IEnumerable?)GetValue(CommentsProperty);
        set => SetValue(CommentsProperty, value);
    }

    public static readonly DependencyProperty VideoPositionOffsetProperty =
        DependencyProperty.Register(nameof(VideoPositionOffset), typeof(TimeSpan), typeof(CommentRendererWin2D), new PropertyMetadata(TimeSpan.Zero, OnRenderingSettingsChanged));

    public TimeSpan VideoPositionOffset
    {
        get => (TimeSpan)GetValue(VideoPositionOffsetProperty);
        set => SetValue(VideoPositionOffsetProperty, value);
    }

    public static readonly DependencyProperty CommentDisplayPredicateProperty =
        DependencyProperty.Register(nameof(CommentDisplayPredicate), typeof(Predicate<IComment>), typeof(CommentRendererWin2D), new PropertyMetadata(new Predicate<IComment>(static _ => true), OnRenderingSettingsChanged));

    public Predicate<IComment> CommentDisplayPredicate
    {
        get => (Predicate<IComment>)GetValue(CommentDisplayPredicateProperty);
        set => SetValue(CommentDisplayPredicateProperty, value);
    }

    private static void OnRenderingSettingsChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        ((CommentRendererWin2D)sender).ResetComments();
    }

    private static void OnTextRenderModeChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var renderer = (CommentRendererWin2D)sender;
        renderer.CreateTextImageAction = (CommentTextRenderMode)e.NewValue switch
        {
            CommentTextRenderMode.OffsetShadow => renderer.CreateTextImageAsShadow,
            CommentTextRenderMode.Outline => renderer.CreateTextImageAsOutline,
            _ => throw new ArgumentOutOfRangeException(nameof(e.NewValue), e.NewValue, null)
        };
        renderer.ResetComments();
    }

    private static void OnCommentUpdateFrequencyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        ((CommentRendererWin2D)sender)._lastRenderTimestamp = 0;
    }

    private static void OnMediaPlayerChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var renderer = (CommentRendererWin2D)sender;
        renderer.ResetVideoPositionClock();
        if (renderer._isLoaded)
        {
            if (e.OldValue is MediaPlayer oldPlayer)
            {
                oldPlayer.PlaybackSession.PlaybackStateChanged -= renderer.PlaybackSession_PlaybackStateChanged;
                oldPlayer.PlaybackSession.PositionChanged -= renderer.PlaybackSession_PositionChanged;
                oldPlayer.PlaybackSession.SeekCompleted -= renderer.PlaybackSession_SeekCompleted;
            }

            if (e.NewValue is MediaPlayer newPlayer)
            {
                newPlayer.PlaybackSession.PlaybackStateChanged += renderer.PlaybackSession_PlaybackStateChanged;
                newPlayer.PlaybackSession.PositionChanged += renderer.PlaybackSession_PositionChanged;
                newPlayer.PlaybackSession.SeekCompleted += renderer.PlaybackSession_SeekCompleted;
            }

            renderer.ResetComments();
            renderer.UpdateRenderingSubscription();
        }
    }

    private static void OnCommentsChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var renderer = (CommentRendererWin2D)sender;
        if (e.OldValue is INotifyCollectionChanged oldCollection)
        {
            oldCollection.CollectionChanged -= renderer.Comments_CollectionChanged;
        }
        else if (e.OldValue is IObservableVector<object> oldVector)
        {
            oldVector.VectorChanged -= renderer.Comments_VectorChanged;
        }

        if (e.NewValue is INotifyCollectionChanged newCollection)
        {
            newCollection.CollectionChanged += renderer.Comments_CollectionChanged;
        }
        else if (e.NewValue is IObservableVector<object> newVector)
        {
            newVector.VectorChanged += renderer.Comments_VectorChanged;
        }

        renderer.ResetComments();
    }

    private void Comments_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_dispatcherQueue.TryEnqueue(() => ApplyCollectionChange(e)))
        {
            throw new InvalidOperationException("Unable to dispatch a comment collection update to the UI thread.");
        }
    }

    private void Comments_VectorChanged(IObservableVector<object> sender, IVectorChangedEventArgs e)
    {
        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded)
            {
                return;
            }

            if (e.CollectionChange == CollectionChange.ItemInserted && sender[(int)e.Index] is IComment comment)
            {
                AddOrQueueComment(comment, CreateFrameData());
                InvalidateCanvas();
            }
            else
            {
                ResetComments();
            }
        }))
        {
            throw new InvalidOperationException("Unable to dispatch a comment vector update to the UI thread.");
        }
    }

    private void ApplyCollectionChange(NotifyCollectionChangedEventArgs e)
    {
        if (!_isLoaded)
        {
            return;
        }

        var frame = CreateFrameData();
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is not null)
        {
            foreach (var item in e.NewItems)
            {
                if (item is IComment comment)
                {
                    AddOrQueueComment(comment, in frame);
                }
            }
        }
        else if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems is not null)
        {
            foreach (var item in e.OldItems)
            {
                if (item is IComment comment)
                {
                    RemoveComment(comment);
                }
            }
        }
        else
        {
            ResetComments(frame);
        }

        InvalidateCanvas();
    }

    private void CommentRenderer_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isLoaded)
        {
            return;
        }

        _isLoaded = true;
        _visibilityChangedToken = RegisterPropertyChangedCallback(VisibilityProperty, Visibility_PropertyChanged);
        CommentCanvas.SizeChanged += CommentCanvas_SizeChanged;
        DisplayInformation.GetForCurrentView().DpiChanged += DisplayInformation_DpiChanged;
        EnsureSwapChainSize();
        if (MediaPlayer is not null)
        {
            MediaPlayer.PlaybackSession.PlaybackStateChanged += PlaybackSession_PlaybackStateChanged;
            MediaPlayer.PlaybackSession.PositionChanged += PlaybackSession_PositionChanged;
            MediaPlayer.PlaybackSession.SeekCompleted += PlaybackSession_SeekCompleted;
        }

        UpdateRenderingSubscription();
        if (Visibility == Visibility.Visible)
        {
            ResetComments();
        }
    }

    private void CommentRenderer_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!_isLoaded)
        {
            return;
        }

        _isLoaded = false;
        ResetVideoPositionClock();
        UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityChangedToken);
        CommentCanvas.SizeChanged -= CommentCanvas_SizeChanged;
        DisplayInformation.GetForCurrentView().DpiChanged -= DisplayInformation_DpiChanged;
        UpdateRenderingSubscription();
        if (MediaPlayer is not null)
        {
            MediaPlayer.PlaybackSession.PlaybackStateChanged -= PlaybackSession_PlaybackStateChanged;
            MediaPlayer.PlaybackSession.PositionChanged -= PlaybackSession_PositionChanged;
            MediaPlayer.PlaybackSession.SeekCompleted -= PlaybackSession_SeekCompleted;
        }

        ClearComments();
        _commentTextFormat?.Dispose();
        _commentTextFormat = null;
        ReleaseCanvasResources();
    }

    private void Visibility_PropertyChanged(DependencyObject sender, DependencyProperty property)
    {
        if (!_isLoaded)
        {
            return;
        }

        if (Visibility == Visibility.Visible)
        {
            UpdateRenderingSubscription();
            ResetComments();
        }
        else
        {
            UpdateRenderingSubscription();
            ClearComments();
        }
    }

    private void PlaybackSession_PositionChanged(MediaPlaybackSession sender, object args)
    {
        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded || !ReferenceEquals(MediaPlayer?.PlaybackSession, sender))
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var position = sender.Position;
            var playbackState = sender.PlaybackState;
            var playbackRate = GetPlaybackRate(sender);
            var isBackwardSeek = _hasVideoPosition
                && ReferenceEquals(sender, _videoPositionSession)
                && position < _lastPlaybackSessionPosition;

            if (!_hasVideoPosition
                || !ReferenceEquals(sender, _videoPositionSession)
                || playbackState != _videoPositionPlaybackState
                || playbackRate != _videoPositionPlaybackRate
                || playbackState != MediaPlaybackState.Playing
                || isBackwardSeek)
            {
                SetVideoPosition(sender, position, now);
            }
            else
            {
                AdvanceVideoPosition(sender, now);
                _lastPlaybackSessionPosition = position;
                if (position > _videoPosition)
                {
                    SetVideoPosition(sender, position, now);
                }
            }

            if (playbackState != MediaPlaybackState.Playing || isBackwardSeek)
            {
                ResetComments();
                InvalidateCanvas();
            }
        }))
        {
            throw new InvalidOperationException("Unable to dispatch a playback position update to the UI thread.");
        }
    }

    private void PlaybackSession_SeekCompleted(MediaPlaybackSession sender, object args)
    {
        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded || !ReferenceEquals(MediaPlayer?.PlaybackSession, sender))
            {
                return;
            }

            SetVideoPosition(sender, sender.Position, Stopwatch.GetTimestamp());
            ResetComments();
            InvalidateCanvas();
        }))
        {
            throw new InvalidOperationException("Unable to dispatch a playback seek update to the UI thread.");
        }
    }

    private void CommentCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _commentBaseScale = null;
        if (_isLoaded)
        {
            EnsureSwapChainSize();
        }
        ResetComments();
    }

    private void DisplayInformation_DpiChanged(DisplayInformation sender, object args)
    {
        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded)
            {
                return;
            }

            _commentBaseScale = null;
            EnsureSwapChainSize();
            ResetComments();
        }))
        {
            throw new InvalidOperationException("Unable to dispatch a display DPI update to the UI thread.");
        }
    }

    private void PlaybackSession_PlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            TickCommentRendering();
            UpdateRenderingSubscription();
            InvalidateCanvas();
        }))
        {
            throw new InvalidOperationException("Unable to dispatch a playback state update to the UI thread.");
        }
    }

    private void CompositionTarget_Rendering(object sender, object e)
    {
        var session = MediaPlayer?.PlaybackSession;
        if (_isLoaded
            && Visibility == Visibility.Visible
            && session?.PlaybackState == MediaPlaybackState.Playing)
        {
            AdvanceVideoPosition(session, Stopwatch.GetTimestamp());
            if (_activeComments.Count == 0 && _pendingComments.Count == 0)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var intervalTicks = (long)(Stopwatch.Frequency / GetEffectiveCommentUpdateFrequencyHz());
            var elapsedTicks = now - _lastRenderTimestamp;
            var toleranceTicks = (long)(Stopwatch.Frequency * RenderIntervalToleranceMilliseconds / 1000.0);
            if (_lastRenderTimestamp != 0 && elapsedTicks + toleranceTicks < intervalTicks)
            {
                return;
            }

            if (_lastRenderTimestamp == 0)
            {
                _lastRenderTimestamp = now;
            }
            else
            {
                var elapsedIntervals = Math.Max(1L, (elapsedTicks + toleranceTicks) / intervalTicks);
                _lastRenderTimestamp += elapsedIntervals * intervalTicks;
            }

            TickCommentRendering();
        }
    }

    private void UpdateRenderingSubscription()
    {
        var shouldSubscribe = _isLoaded
            && Visibility == Visibility.Visible
            && MediaPlayer?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        if (shouldSubscribe == _isRenderingSubscribed)
        {
            return;
        }

        if (shouldSubscribe)
        {
            CompositionTarget.Rendering += CompositionTarget_Rendering;
        }
        else
        {
            CompositionTarget.Rendering -= CompositionTarget_Rendering;
        }

        _isRenderingSubscribed = shouldSubscribe;
        _lastRenderTimestamp = 0;
        ResetVideoPositionClock();
    }

    private double GetEffectiveCommentUpdateFrequencyHz()
    {
        var frequency = CommentUpdateFrequencyHz;
        if (double.IsNaN(frequency) || double.IsInfinity(frequency))
        {
            return PlayerSettings.DefaultCommentUpdateFrequencyHz;
        }

        return Math.Min(PlayerSettings.MaximumCommentUpdateFrequencyHz, Math.Max(PlayerSettings.MinimumCommentUpdateFrequencyHz, Math.Round(frequency)));
    }

    private void CanvasDevice_DeviceLost(CanvasDevice sender, object args)
    {
        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded || !ReferenceEquals(sender, _canvasDevice))
            {
                return;
            }

            _commentTextImagesNeedRecreation = _activeComments.Count > 0;
            ReleaseCanvasResources();
            if (EnsureSwapChainSize())
            {
                RenderCanvas();
            }
        }))
        {
            throw new InvalidOperationException("Unable to dispatch a canvas device recovery to the UI thread.");
        }
    }

    private void RecreateCommentTextImages()
    {
        var swapChain = _canvasSwapChain ?? throw new InvalidOperationException("The comment swap chain is not initialized.");
        foreach (var item in _activeComments)
        {
            using var layout = CreateTextLayout(item, swapChain);
            CreateTextImage(item, layout, swapChain);
        }
    }

    private void RenderCanvas()
    {
        if (!_isLoaded || Visibility != Visibility.Visible || !EnsureSwapChainSize())
        {
            return;
        }

        var swapChain = _canvasSwapChain ?? throw new InvalidOperationException("The comment swap chain is not initialized.");
        var frame = CreateFrameData();
        using (var drawingSession = swapChain.CreateDrawingSession(Colors.Transparent))
        {
            DrawComments(drawingSession, in frame, _regularComments);
            DrawComments(drawingSession, in frame, _elevatedOwnerComments);
        }

        swapChain.Present();
    }

    private bool EnsureSwapChainSize()
    {
        if (!_isLoaded || CommentCanvas.ActualWidth <= 0 || CommentCanvas.ActualHeight <= 0)
        {
            return false;
        }

        var width = (float)CommentCanvas.ActualWidth;
        var height = (float)CommentCanvas.ActualHeight;
        var dpi = DisplayInformation.GetForCurrentView().LogicalDpi;
        var recreateTextImages = _commentTextImagesNeedRecreation
            || (_canvasSwapChain is not null && _canvasDpi != dpi);

        if (_canvasDevice is null)
        {
            _canvasDevice = new CanvasDevice();
            _canvasDevice.DeviceLost += CanvasDevice_DeviceLost;
        }
        var canvasDevice = _canvasDevice ?? throw new InvalidOperationException("The comment canvas device is not initialized.");

        if (_canvasSwapChain is null || _canvasDpi != dpi)
        {
            ReleaseSwapChain();
            _canvasSwapChain = new CanvasSwapChain(
                canvasDevice,
                width,
                height,
                dpi,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                CanvasAlphaMode.Premultiplied);
            _canvasDpi = dpi;
            CommentCanvas.SwapChain = _canvasSwapChain;

            if (recreateTextImages)
            {
                RecreateCommentTextImages();
                _commentTextImagesNeedRecreation = false;
            }
        }
        else if (_canvasSwapChain.Size.Width != width || _canvasSwapChain.Size.Height != height)
        {
            _canvasSwapChain.ResizeBuffers(width, height);
        }

        return true;
    }

    private void ReleaseSwapChain()
    {
        if (_canvasSwapChain is null)
        {
            return;
        }

        CommentCanvas.SwapChain = null;
        _canvasSwapChain.Dispose();
        _canvasSwapChain = null;
        _canvasDpi = 0;
    }

    private void ReleaseCanvasResources()
    {
        ReleaseSwapChain();
        if (_canvasDevice is not null)
        {
            _canvasDevice.DeviceLost -= CanvasDevice_DeviceLost;
            _canvasDevice.Dispose();
            _canvasDevice = null;
        }
    }

    private void DrawComments(CanvasDrawingSession drawingSession, in RenderFrame frame, List<RenderItem> comments)
    {
        foreach (var item in comments)
        {
            var textImage = item.TextImage ?? throw new InvalidOperationException("A comment text image was not created before drawing.");
            if (item.EndPosition <= frame.CurrentVpos)
            {
                continue;
            }

            var x = item.DisplayMode == CommentDisplayMode.Scrolling
                ? GetScrollPosition(item, frame.CanvasWidth, frame.CurrentVpos)
                : item.HorizontalPosition;
            var position = new Vector2((float)x, (float)item.VerticalPosition);
            drawingSession.DrawImage(textImage, position + new Vector2(item.TextImageOffsetX, item.TextImageOffsetY));
        }
    }

    private void InvalidateCanvas()
    {
        if (_isLoaded)
        {
            RenderCanvas();
        }
    }

    private void TickCommentRendering(bool invalidateCanvas = true)
    {
        if (!_isLoaded || Visibility != Visibility.Visible || _isUpdating || MediaPlayer is null)
        {
            return;
        }

        _isUpdating = true;
        try
        {
            var frame = CreateFrameData();
            var shouldInvalidateCanvas = false;
            if (frame.PlaybackState == MediaPlaybackState.Playing)
            {
                foreach (var item in _activeComments)
                {
                    if (item.DisplayMode == CommentDisplayMode.Scrolling)
                    {
                        shouldInvalidateCanvas = true;
                        break;
                    }
                }
            }

            var positionDifference = (frame.CurrentVpos - _previousPosition).TotalSeconds;
            var playbackStateChanged = _previousPlaybackState.HasValue && _previousPlaybackState.Value != frame.PlaybackState;

            if (!playbackStateChanged && Math.Abs(positionDifference) > 1.0 && !(positionDifference > 0 && positionDifference <= frame.DisplayDuration.TotalSeconds))
            {
                ResetComments(frame, invalidateCanvas: false);
                shouldInvalidateCanvas = true;
            }

            _previousPlaybackState = frame.PlaybackState;
            _previousPosition = frame.CurrentVpos;

            for (var i = _activeComments.Count - 1; i >= 0; i--)
            {
                if (_activeComments[i].EndPosition <= frame.CurrentVpos)
                {
                    RemoveComment(_activeComments[i].Comment);
                    shouldInvalidateCanvas = true;
                }
            }

            var pendingThrough = frame.CurrentVpos + TimeSpan.FromMilliseconds(100);
            var addedCount = 0;
            while (_pendingComments.Count > 0 && addedCount < 25)
            {
                var pendingComment = _pendingComments.Min!;
                if (pendingComment.VideoPosition > pendingThrough)
                {
                    break;
                }

                _pendingComments.Remove(pendingComment);
                _pendingCommentLookup.Remove(pendingComment.Comment);
                AddComment(pendingComment.Comment, in frame);
                addedCount++;
                shouldInvalidateCanvas = true;
            }

            if (invalidateCanvas && shouldInvalidateCanvas)
            {
                InvalidateCanvas();
            }
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void ResetComments(RenderFrame? frame = null, bool invalidateCanvas = true)
    {
        ClearComments(invalidateCanvas: false);
        if (!_isLoaded || Visibility != Visibility.Visible || Comments is null)
        {
            if (invalidateCanvas)
            {
                InvalidateCanvas();
            }

            return;
        }

        var currentFrame = frame ?? CreateFrameData();
        foreach (var value in Comments)
        {
            if (value is IComment comment)
            {
                AddOrQueueComment(comment, in currentFrame);
            }
        }

        _previousPosition = currentFrame.CurrentVpos;
        _previousPlaybackState = currentFrame.PlaybackState;
        TickCommentRendering(invalidateCanvas: false);
        if (invalidateCanvas)
        {
            InvalidateCanvas();
        }
    }

    private void ClearComments(bool invalidateCanvas = true)
    {
        foreach (var item in _activeComments)
        {
            item.Dispose();
        }

        _activeComments.Clear();
        _regularComments.Clear();
        _elevatedOwnerComments.Clear();
        _commentToRenderItem.Clear();
        _pendingComments.Clear();
        _pendingCommentLookup.Clear();
        _previousStreamCommentsByLine.Clear();
        _previousTopCommentsByLine.Clear();
        _previousBottomCommentsByLine.Clear();
        if (invalidateCanvas)
        {
            InvalidateCanvas();
        }
    }

    private RenderFrame CreateFrameData()
    {
        var session = MediaPlayer?.PlaybackSession;
        var playbackRate = (float)(session?.PlaybackRate ?? 1.0);
        if (playbackRate <= 0)
        {
            playbackRate = 1.0f;
        }

        var duration = DefaultDisplayDuration;
        var displayDurationAtPlaybackRate = duration * playbackRate;
        var inverseDisplayDurationInMs = displayDurationAtPlaybackRate.TotalMilliseconds > 0
            ? 1.0f / (float)displayDurationAtPlaybackRate.TotalMilliseconds
            : 0;

        return new RenderFrame(
            CurrentVpos,
            (int)CommentCanvas.ActualWidth,
            (float)CommentCanvas.ActualHeight,
            (float)CommentCanvas.ActualWidth * 0.5f,
            (float)CommentSizeScale,
            (float)Math.Floor((float)FontSize * TextBGOffsetBias),
            CommentDefaultColor == default ? Colors.WhiteSmoke : CommentDefaultColor,
            duration,
            inverseDisplayDurationInMs,
            session?.PlaybackState ?? MediaPlaybackState.Paused,
            playbackRate);
    }

    private TimeSpan CurrentVpos
    {
        get
        {
            AdvanceVideoPosition(MediaPlayer?.PlaybackSession, Stopwatch.GetTimestamp());
            return _videoPosition + VideoPositionOffset;
        }
    }

    private void AdvanceVideoPosition(MediaPlaybackSession? session, long now)
    {
        var playbackState = session?.PlaybackState ?? MediaPlaybackState.Paused;
        var playbackRate = GetPlaybackRate(session);
        if (!_hasVideoPosition
            || !ReferenceEquals(session, _videoPositionSession)
            || playbackState != _videoPositionPlaybackState
            || playbackRate != _videoPositionPlaybackRate
            || playbackState != MediaPlaybackState.Playing)
        {
            SetVideoPosition(session, session?.Position ?? TimeSpan.Zero, now);
            return;
        }

        var elapsedTicks = Math.Max(0L, now - _videoPositionTimestamp);
        _videoPosition += TimeSpan.FromSeconds(elapsedTicks / (double)Stopwatch.Frequency * playbackRate);
        _videoPositionTimestamp = now;
    }

    private void SetVideoPosition(MediaPlaybackSession? session, TimeSpan position, long now)
    {
        _videoPositionSession = session;
        _videoPosition = position;
        _lastPlaybackSessionPosition = position;
        _videoPositionTimestamp = now;
        _videoPositionPlaybackState = session?.PlaybackState ?? MediaPlaybackState.Paused;
        _videoPositionPlaybackRate = GetPlaybackRate(session);
        _hasVideoPosition = true;
    }

    private static double GetPlaybackRate(MediaPlaybackSession? session)
    {
        var playbackRate = session?.PlaybackRate ?? 1.0;
        return double.IsNaN(playbackRate) || double.IsInfinity(playbackRate) || playbackRate <= 0
            ? 1.0
            : playbackRate;
    }

    private void ResetVideoPositionClock()
    {
        _videoPositionSession = null;
        _videoPositionTimestamp = 0;
        _hasVideoPosition = false;
    }

    private void AddOrQueueComment(IComment comment, in RenderFrame frame)
    {
        if (_commentToRenderItem.ContainsKey(comment) || _pendingCommentLookup.ContainsKey(comment))
        {
            return;
        }

        if (comment.VideoPosition > frame.CurrentVpos)
        {
            var pendingComment = new PendingComment(comment, comment.VideoPosition, _pendingCommentSequence++);
            _pendingComments.Add(pendingComment);
            _pendingCommentLookup.Add(comment, pendingComment);
        }
        else
        {
            AddComment(comment, frame);
        }
    }

    private void AddComment(IComment comment, in RenderFrame frame)
    {
        if (_commentToRenderItem.ContainsKey(comment)
            || frame.DisplayDuration <= TimeSpan.Zero
            || comment.VideoPosition + frame.DisplayDuration <= frame.CurrentVpos
            || CommentDisplayPredicate?.Invoke(comment) is false)
        {
            return;
        }

        comment.ApplyCommands();
        if (comment.IsInvisible)
        {
            return;
        }

        var fontSize = CulcCommentFontSize(comment, frame);
        var commentColor = comment.Color ?? frame.CommentDefaultColor;
        var item = new RenderItem(
            comment,
            comment.CommentText_Transformed,
            commentColor,
            GetShadowColor(commentColor),
            fontSize,
            frame.TextBGOffset,
            comment.DisplayMode,
            comment.VideoPosition,
            comment.VideoPosition + frame.DisplayDuration * frame.PlaybackRate,
            frame.InverseCommentDisplayDurationInMs,
            comment.IsOwnerComment);

        var swapChain = _canvasSwapChain ?? throw new InvalidOperationException("The comment swap chain is not initialized.");
        using var layout = CreateTextLayout(item, swapChain);
        if (!ApplyPlacement(item, in frame))
        {
            item.Dispose();
            return;
        }

        try
        {
            CreateTextImage(item, layout, swapChain);
        }
        catch
        {
            RemoveFromLines(_previousStreamCommentsByLine, item);
            RemoveFromLines(_previousTopCommentsByLine, item);
            RemoveFromLines(_previousBottomCommentsByLine, item);
            item.Dispose();
            throw;
        }

        _activeComments.Add(item);
        (item.IsElevatedOwnerComment ? _elevatedOwnerComments : _regularComments).Add(item);
        _commentToRenderItem.Add(comment, item);
    }

    private CanvasTextLayout CreateTextLayout(RenderItem item, ICanvasResourceCreator resourceCreator)
    {
        _commentTextFormat ??= new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontWeight = ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 13)
                    ? FontWeights.SemiBold
                    : FontWeights.Medium,
            WordWrapping = CanvasWordWrapping.NoWrap
        };
        var format = _commentTextFormat;
        format.FontSize = (float)item.FontSize;

        var layout = new CanvasTextLayout(resourceCreator, item.Text, format, 1000000, 1000000);
        var bounds = layout.DrawBounds;
        item.TextWidth = (float)bounds.Width;
        item.TextHeight = (float)bounds.Height;
        return layout;
    }

    private void CreateTextImage(RenderItem item, CanvasTextLayout layout, ICanvasResourceCreatorWithDpi resourceCreator)
    {
        item.TextImage?.Dispose();
        item.TextImage = null;
        CreateTextImageAction(item, layout, resourceCreator);
    }

    private void CreateTextImageAsShadow(RenderItem item, CanvasTextLayout layout, ICanvasResourceCreatorWithDpi resourceCreator)
    {
        var bounds = layout.DrawBounds;
        const double padding = 1.0;
        var left = Math.Floor(Math.Min(bounds.Left, bounds.Left + item.TextBGOffsetX)) - padding;
        var top = Math.Floor(Math.Min(bounds.Top, bounds.Top + item.TextBGOffsetY)) - padding;
        var right = Math.Ceiling(Math.Max(bounds.Right, bounds.Right + item.TextBGOffsetX)) + padding;
        var bottom = Math.Ceiling(Math.Max(bounds.Bottom, bounds.Bottom + item.TextBGOffsetY)) + padding;
        var width = (float)Math.Max(1.0, right - left);
        var height = (float)Math.Max(1.0, bottom - top);
        var textImage = new CanvasRenderTarget(resourceCreator, width, height);

        try
        {
            using (var drawingSession = textImage.CreateDrawingSession())
            {
                drawingSession.Clear(Colors.Transparent);

                var shadowColor = item.BackTextColor;
                shadowColor.A = (byte)(shadowColor.A * BackgroundTextOpacity);
                var textPosition = new Vector2((float)-left, (float)-top);
                drawingSession.DrawTextLayout(
                    layout,
                    new Vector2(textPosition.X + item.TextBGOffsetX, textPosition.Y + item.TextBGOffsetY),
                    shadowColor);
                drawingSession.DrawTextLayout(layout, textPosition, item.TextColor);
            }

            item.TextImage = textImage;
            item.TextImageOffsetX = (float)left;
            item.TextImageOffsetY = (float)top;
        }
        catch
        {
            textImage.Dispose();
            throw;
        }
    }

    private void CreateTextImageAsOutline(RenderItem item, CanvasTextLayout layout, ICanvasResourceCreatorWithDpi resourceCreator)
    {
        var bounds = layout.DrawBounds;
        var outlineWidth = Math.Max(1.0f, item.FontSize * TextOutlineWidthRatio);
        var padding = Math.Ceiling(outlineWidth / 2.0) + 1.0;
        var left = Math.Floor(bounds.Left) - padding;
        var top = Math.Floor(bounds.Top) - padding;
        var right = Math.Ceiling(bounds.Right) + padding;
        var bottom = Math.Ceiling(bounds.Bottom) + padding;
        var width = (float)Math.Max(1.0, right - left);
        var height = (float)Math.Max(1.0, bottom - top);
        var textImage = new CanvasRenderTarget(resourceCreator, width, height);

        try
        {
            using (var drawingSession = textImage.CreateDrawingSession())
            {
                drawingSession.Clear(Colors.Transparent);
                drawingSession.Antialiasing = CanvasAntialiasing.Antialiased;
                drawingSession.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
                var outlineColor = item.BackTextColor;
                outlineColor.A = (byte)(outlineColor.A / 2 * BackgroundTextOpacity);
                var textPosition = new Vector2((float)-left, (float)-top);
                using var textGeometry = CanvasGeometry.CreateText(layout);
                drawingSession.DrawGeometry(textGeometry, textPosition, outlineColor, outlineWidth);
                drawingSession.DrawTextLayout(layout, textPosition, item.TextColor);
            }

            item.TextImage = textImage;
            item.TextImageOffsetX = (float)left;
            item.TextImageOffsetY = (float)top;
        }
        catch
        {
            textImage.Dispose();
            throw;
        }
    }

    private float CulcCommentFontSize(IComment comment, RenderFrame frame)
    {
        const float PixelToPoint = 0.75f;
        const float SmallFontScaleWithPtP = 0.75f * PixelToPoint;
        const float BigFontScaleWithPtP = 1.25f * PixelToPoint;
        var commentFontScale = comment.SizeMode switch
        {
            CommentSizeMode.Big => BigFontScaleWithPtP,
            CommentSizeMode.Small => SmallFontScaleWithPtP,
            _ => PixelToPoint
        };

        _commentBaseScale ??= Math.Max(frame.CanvasHeight * BaseCommentSizeRatioByCanvasHeight, 24);
        return _commentBaseScale.Value * frame.FontScale * commentFontScale;
    }

    private bool ApplyPlacement(RenderItem item, in RenderFrame frame)
    {
        if (item.DisplayMode == CommentDisplayMode.Scrolling)
        {
            var insertPosition = -1;
            var verticalPosition = 8.0f;

            for (var i = 0; i < _previousStreamCommentsByLine.Count; i++)
            {
                var previous = _previousStreamCommentsByLine[i];
                if (previous is null || previous.Comment is null)
                {
                    insertPosition = i;
                    break;
                }

                if (!IsStreamCommentCollision(previous, item, frame.CanvasWidth))
                {
                    insertPosition = i;
                    break;
                }

                verticalPosition += previous.TextHeight + previous.TextHeight * CommentVerticalMarginRatio;
            }

            while (FindVerticalStreamCollision(item, verticalPosition, in frame) is { } verticalCollision)
            {
                verticalPosition = verticalCollision.VerticalPosition
                    + verticalCollision.TextHeight
                    + Math.Max(verticalCollision.TextHeight, item.TextHeight) * CommentVerticalMarginRatio;
            }

            if (verticalPosition + item.TextHeight > frame.CanvasHeight)
            {
                return false;
            }

            item.VerticalPosition = verticalPosition;
            if (insertPosition < 0)
            {
                _previousStreamCommentsByLine.Add(item);
            }
            else
            {
                _previousStreamCommentsByLine[insertPosition] = item;
            }

            return true;
        }

        if (item.DisplayMode == CommentDisplayMode.Top)
        {
            var insertPosition = -1;
            var verticalPosition = 8.0f;
            for (var i = 0; i < _previousTopCommentsByLine.Count; i++)
            {
                var previous = _previousTopCommentsByLine[i];
                if (previous is null || previous.Comment is null)
                {
                    insertPosition = i;
                    break;
                }

                verticalPosition += previous.TextHeight + previous.TextHeight * CommentVerticalMarginRatio;
            }

            if (verticalPosition + item.TextHeight > frame.CanvasHeight)
            {
                return false;
            }

            item.VerticalPosition = verticalPosition;
            item.HorizontalPosition = frame.HalfCanvasWidth - item.TextWidth * 0.5f;
            SetLine(_previousTopCommentsByLine, insertPosition, item);
            return true;
        }

        if (item.DisplayMode == CommentDisplayMode.Bottom)
        {
            var insertPosition = -1;
            var verticalPosition = frame.CanvasHeight - item.TextHeight - BottomCommentMargin;
            for (var i = 0; i < _previousBottomCommentsByLine.Count; i++)
            {
                var previous = _previousBottomCommentsByLine[i];
                if (previous is null || previous.Comment is null)
                {
                    insertPosition = i;
                    break;
                }

                verticalPosition -= previous.TextHeight + previous.TextHeight * CommentVerticalMarginRatio;
            }

            if (verticalPosition < 0)
            {
                return false;
            }

            item.VerticalPosition = verticalPosition;
            item.HorizontalPosition = frame.HalfCanvasWidth - item.TextWidth * 0.5f;
            SetLine(_previousBottomCommentsByLine, insertPosition, item);
            return true;
        }

        item.HorizontalPosition = frame.HalfCanvasWidth - item.TextWidth * 0.5f;
        item.VerticalPosition = frame.CanvasHeight * 0.5f - item.TextHeight * 0.5f;
        return true;
    }

    private RenderItem? FindVerticalStreamCollision(RenderItem item, float verticalPosition, in RenderFrame frame)
    {
        var currentBottom = verticalPosition + item.TextHeight;
        foreach (var previous in _activeComments)
        {
            if (previous.DisplayMode != CommentDisplayMode.Scrolling
                || previous.EndPosition <= frame.CurrentVpos
                || !IsStreamCommentCollision(previous, item, frame.CanvasWidth))
            {
                continue;
            }

            var previousBottom = previous.VerticalPosition + previous.TextHeight;
            if (verticalPosition < previousBottom && previous.VerticalPosition < currentBottom)
            {
                return previous;
            }
        }

        return null;
    }

    private static bool IsStreamCommentCollision(RenderItem previous, RenderItem current, int canvasWidth)
    {
        if (previous.EndPosition > CalcReachLeftEdge(current, canvasWidth)
            && CalcTextShowRightEdgeTime(previous, canvasWidth) > current.VideoPosition)
        {
            return true;
        }

        var overlapStart = Math.Max(previous.VideoPosition.TotalMilliseconds, current.VideoPosition.TotalMilliseconds);
        var overlapEnd = Math.Min(previous.EndPosition.TotalMilliseconds, current.EndPosition.TotalMilliseconds);
        if (overlapStart >= overlapEnd)
        {
            return false;
        }

        var previousLeft = GetScrollPositionAt(previous, canvasWidth, overlapStart);
        var currentLeft = GetScrollPositionAt(current, canvasWidth, overlapStart);
        var previousSpeed = (canvasWidth + previous.TextWidth) * previous.InverseCommentDisplayDurationInMs;
        var currentSpeed = (canvasWidth + current.TextWidth) * current.InverseCommentDisplayDurationInMs;
        var startOffset = 0.0;
        var endOffset = overlapEnd - overlapStart;

        return RestrictToNegativeGap(
                previousLeft - currentLeft - current.TextWidth,
                currentSpeed - previousSpeed,
                ref startOffset,
                ref endOffset)
            && RestrictToNegativeGap(
                currentLeft - previousLeft - previous.TextWidth,
                previousSpeed - currentSpeed,
                ref startOffset,
                ref endOffset);
    }

    private static double GetScrollPositionAt(RenderItem item, int canvasWidth, double positionMilliseconds)
    {
        return (canvasWidth + item.TextWidth)
            * ((item.EndPosition.TotalMilliseconds - positionMilliseconds) * item.InverseCommentDisplayDurationInMs)
            - item.TextWidth;
    }

    private static bool RestrictToNegativeGap(double gapAtStart, double gapChangePerMillisecond, ref double startOffset, ref double endOffset)
    {
        if (gapChangePerMillisecond == 0)
        {
            return gapAtStart < 0;
        }

        var zeroOffset = -gapAtStart / gapChangePerMillisecond;
        if (gapChangePerMillisecond > 0)
        {
            endOffset = Math.Min(endOffset, zeroOffset);
        }
        else
        {
            startOffset = Math.Max(startOffset, zeroOffset);
        }

        return startOffset < endOffset;
    }

    private static void SetLine(List<RenderItem?> lines, int insertPosition, RenderItem item)
    {
        if (insertPosition < 0)
        {
            lines.Add(item);
        }
        else
        {
            lines[insertPosition] = item;
        }
    }

    private static float GetScrollPosition(RenderItem item, int canvasWidth, TimeSpan currentVpos)
    {
        return (canvasWidth + item.TextWidth)
            * ((float)(item.EndPosition - currentVpos).TotalMilliseconds * item.InverseCommentDisplayDurationInMs)
            - item.TextWidth;
    }

    private static TimeSpan CalcMoveCommentWidthTime(RenderItem item, int canvasWidth)
    {
        var speed = (canvasWidth + item.TextWidth) * item.InverseCommentDisplayDurationInMs;
        if (speed <= 0)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromMilliseconds(item.TextWidth / speed);
    }

    private static TimeSpan CalcTextShowRightEdgeTime(RenderItem item, int canvasWidth)
    {
        return item.VideoPosition + CalcMoveCommentWidthTime(item, canvasWidth);
    }

    private static TimeSpan CalcReachLeftEdge(RenderItem item, int canvasWidth)
    {
        return item.EndPosition - CalcMoveCommentWidthTime(item, canvasWidth);
    }

    private void RemoveComment(IComment comment)
    {
        if (_pendingCommentLookup.Remove(comment, out var pendingComment))
        {
            _pendingComments.Remove(pendingComment);
        }

        if (!_commentToRenderItem.Remove(comment, out var item))
        {
            return;
        }

        _activeComments.Remove(item);
        (item.IsElevatedOwnerComment ? _elevatedOwnerComments : _regularComments).Remove(item);
        if (comment.IsScrolling)
        {
            RemoveFromLines(_previousStreamCommentsByLine, item);
        }
        else
        {
            RemoveFromLines(_previousTopCommentsByLine, item);
            RemoveFromLines(_previousBottomCommentsByLine, item);
        }
        item.Dispose();
    }

    private static void RemoveFromLines(List<RenderItem?> lines, RenderItem item)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i] == item)
            {
                lines[i] = null;
            }
        }
    }

    private Color GetShadowColor(Color sourceColor)
    {
        if (_shadowColorCache.TryGetValue(sourceColor, out var shadowColor))
        {
            return shadowColor;
        }

        var luminance = 255 - (byte)(0.299f * sourceColor.R + 0.587f * sourceColor.G + 0.114f * sourceColor.B);
        var shadow = luminance > 196 ? byte.MaxValue : byte.MinValue;
        shadowColor = Color.FromArgb(byte.MaxValue, shadow, shadow, shadow);
        _shadowColorCache.Add(sourceColor, shadowColor);
        return shadowColor;
    }

    private sealed class PendingComment
    {
        public PendingComment(IComment comment, TimeSpan videoPosition, long sequence)
        {
            Comment = comment;
            VideoPosition = videoPosition;
            Sequence = sequence;
        }

        public IComment Comment { get; }
        public TimeSpan VideoPosition { get; }
        public long Sequence { get; }
    }

    private sealed class PendingCommentComparer : IComparer<PendingComment>
    {
        public static readonly PendingCommentComparer Instance = new();

        public int Compare(PendingComment x, PendingComment y)
        {
            var positionComparison = x.VideoPosition.CompareTo(y.VideoPosition);
            return positionComparison != 0
                ? positionComparison
                : y.Sequence.CompareTo(x.Sequence);
        }
    }

    private sealed class RenderItem : IDisposable
    {
        public RenderItem(
            IComment comment,
            string text,
            Color textColor,
            Color backTextColor,
            float fontSize,
            float textBackgroundOffset,
            CommentDisplayMode displayMode,
            TimeSpan videoPosition,
            TimeSpan endPosition,
            float inverseCommentDisplayDurationInMs,
            bool isOwnerComment)
        {
            Comment = comment;
            Text = text;
            TextColor = textColor;
            BackTextColor = backTextColor;
            FontSize = fontSize;
            TextBGOffsetX = textBackgroundOffset;
            TextBGOffsetY = textBackgroundOffset;
            DisplayMode = displayMode;
            VideoPosition = videoPosition;
            EndPosition = endPosition;
            InverseCommentDisplayDurationInMs = inverseCommentDisplayDurationInMs;
            IsOwnerComment = isOwnerComment;
        }

        public IComment Comment { get; }
        public string Text { get; }
        public Color TextColor { get; }
        public Color BackTextColor { get; }
        public float FontSize { get; }
        public float TextBGOffsetX { get; }
        public float TextBGOffsetY { get; }
        public CommentDisplayMode DisplayMode { get; }
        public TimeSpan VideoPosition { get; }
        public TimeSpan EndPosition { get; }
        public float InverseCommentDisplayDurationInMs { get; }
        public bool IsOwnerComment { get; }
        public bool IsElevatedOwnerComment => IsOwnerComment && DisplayMode != CommentDisplayMode.Scrolling;
        public float TextWidth { get; set; }
        public float TextHeight { get; set; }
        public float HorizontalPosition { get; set; }
        public float VerticalPosition { get; set; }
        public CanvasRenderTarget? TextImage { get; set; }
        public float TextImageOffsetX { get; set; }
        public float TextImageOffsetY { get; set; }

        public void Dispose()
        {
            TextImage?.Dispose();
            TextImage = null;
        }
    }

    private readonly struct RenderFrame
    {
        public RenderFrame(
            TimeSpan currentVpos,
            int canvasWidth,
            float canvasHeight,
            float halfCanvasWidth,
            float fontScale,
            float textBackgroundOffset,
            Color commentDefaultColor,
            TimeSpan displayDuration,
            float inverseCommentDisplayDurationInMs,
            MediaPlaybackState playbackState,
            float playbackRate)
        {
            CurrentVpos = currentVpos;
            CanvasWidth = canvasWidth;
            CanvasHeight = canvasHeight;
            HalfCanvasWidth = halfCanvasWidth;
            FontScale = fontScale;
            TextBGOffset = textBackgroundOffset;
            CommentDefaultColor = commentDefaultColor;
            DisplayDuration = displayDuration;
            InverseCommentDisplayDurationInMs = inverseCommentDisplayDurationInMs;
            PlaybackState = playbackState;
            PlaybackRate = playbackRate;
        }

        public TimeSpan CurrentVpos { get; }
        public int CanvasWidth { get; }
        public float CanvasHeight { get; }
        public float HalfCanvasWidth { get; }
        public float FontScale { get; }
        public float TextBGOffset { get; }
        public Color CommentDefaultColor { get; }
        public TimeSpan DisplayDuration { get; }
        public float InverseCommentDisplayDurationInMs { get; }
        public MediaPlaybackState PlaybackState { get; }
        public float PlaybackRate { get; }
    }
}
