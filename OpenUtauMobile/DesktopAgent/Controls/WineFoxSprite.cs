using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Serilog;

namespace OpenUtau.App.Controls
{
    /// <summary>每个可见实例只解码当前装扮与姿态。逐帧裁切位图，不做骨骼计算或重新布局。</summary>
    internal sealed class WineFoxSprite : Control, IDisposable
    {
        private readonly DispatcherTimer timer = new();
        private readonly WineFoxSession session;
        private readonly bool standing;
        private Bitmap? atlas;
        private string? loaded;
        private bool mixerAtlas;
        private int frame;
        private bool loading;
        private long retryAt;
        private bool attached;
        private bool disposed;
        private Visual[] ancestors = [];
        private Window? host;

        public WineFoxSprite(WineFoxSession session, bool standing)
        {
            this.session = session;
            this.standing = standing;
            ClipToBounds = true;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.LowQuality);
            Cursor = new Cursor(StandardCursorType.Hand);
            PropertyChanged += VisibilityChanged;
            timer.Tick += Tick;
            session.Changed += Update;
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            attached = true;
            ancestors = [.. this.GetVisualAncestors()];
            foreach (Visual parent in ancestors) parent.PropertyChanged += VisibilityChanged;
            host = TopLevel.GetTopLevel(this) as Window;
            Update();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            attached = false;
            Unwatch();
            Stop();
            base.OnDetachedFromVisualTree(e);
        }

        private void Unwatch()
        {
            foreach (Visual parent in ancestors) parent.PropertyChanged -= VisibilityChanged;
            ancestors = [];
            host = null;
        }

        private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) Update();
        }

        private bool CanAnimate()
        {
            if (!attached || disposed || !IsVisible || host?.WindowState == WindowState.Minimized) return false;
            foreach (Visual parent in ancestors) if (!parent.IsVisible) return false;
            return true;
        }

        private void Stop()
        {
            timer.Stop();
            atlas?.Dispose();
            atlas = null;
            loaded = null;
            retryAt = 0;
        }

        private void Update()
        {
            if (!CanAnimate())
            {
                Stop();
                return;
            }
            Tick(null, EventArgs.Empty);
        }

        private async Task LoadAtlasAsync(bool mixer)
        {
            loading = true;
            string key = session.SpriteKey;
            try
            {
                using Stream input = session.OpenAtlas(standing, mixer);
                Bitmap decoded = await Task.Run(() => new Bitmap(input));
                int next = session.Pose(standing).Frame;
                if (!CanAnimate() || key != session.SpriteKey || mixer != (next >= WineFoxSession.MixerOffset))
                {
                    decoded.Dispose();
                    return;
                }
                atlas?.Dispose();
                atlas = decoded;
                loaded = key;
                retryAt = 0;
                mixerAtlas = mixer;
                frame = mixer ? next - WineFoxSession.MixerOffset : next;
                InvalidateVisual();
            }
            catch (Exception error)
            {
                retryAt = Environment.TickCount64 + 5000;
                Log.Warning(error, "WineFox atlas could not be loaded: {Key}", key);
            }
            finally
            {
                loading = false;
                if (CanAnimate() && (key != session.SpriteKey ||
                    mixer != (session.Pose(standing).Frame >= WineFoxSession.MixerOffset))) Update();
            }
        }

        private void Tick(object? sender, EventArgs args)
        {
            (int next, int delay) = session.Pose(standing);
            bool mixer = next >= WineFoxSession.MixerOffset;
            if (mixer) next -= WineFoxSession.MixerOffset;
            if ((loaded != session.SpriteKey || mixer != mixerAtlas) && !loading && Environment.TickCount64 >= retryAt)
                _ = LoadAtlasAsync(mixer);
            if (mixer == mixerAtlas && next != frame)
            {
                frame = next;
                InvalidateVisual();
            }
            if (delay <= 0)
            {
                timer.Stop();
                return;
            }
            TimeSpan interval = TimeSpan.FromMilliseconds(Math.Max(8, delay));
            if (timer.Interval != interval) timer.Interval = interval;
            if (!timer.IsEnabled && CanAnimate()) timer.Start();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
            if (atlas == null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
            var (x, y, w, h) = WineFoxSession.FrameBounds(frame, standing, mixerAtlas);
            double scale = Math.Min(Bounds.Width / w, Bounds.Height / h);
            Rect src = new(x, y, w, h);
            Rect dest = new((Bounds.Width - w * scale) / 2, Bounds.Height - h * scale, w * scale, h * scale);
            context.DrawImage(atlas, src, dest);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            PropertyChanged -= VisibilityChanged;
            Unwatch();
            session.Changed -= Update;
            timer.Tick -= Tick;
            Stop();
        }
    }
}
