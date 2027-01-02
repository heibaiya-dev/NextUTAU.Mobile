using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OpenUtauMobile.Services.Hotfixes;

namespace OpenUtauMobile.Controls;

/// <summary>在应用内重复绘制小块设备水印；不捕捉屏幕，不修改工程或导出内容。</summary>
public sealed class ScreenMark : Border
{
    private TopLevel? host;
    private WriteableBitmap? tile;
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!OperatingSystem.IsAndroid() || MobileUpdatePlatform.ScreenIdentifier is not { } identifier) return;
        host = TopLevel.GetTopLevel(this);
        if (host == null) return;
        tile = CreateTile(identifier);
        host.ScalingChanged += OnScalingChanged;
        OnScalingChanged(null, EventArgs.Empty);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (host != null) host.ScalingChanged -= OnScalingChanged;
        host = null;
        Background = null;
        tile?.Dispose();
        tile = null;
        base.OnDetachedFromVisualTree(e);
    }

    private static WriteableBitmap CreateTile(string identifier)
    {
        const int size = ScreenMarkCodec.TileSize;
        byte[] data = ScreenMarkCodec.Encode(identifier);
        WriteableBitmap result = new(new(size, size), new(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using ILockedFramebuffer buffer = result.Lock();
        for (int y = 0; y < size; y++)
            Marshal.Copy(data, y * size * 4, buffer.Address + y * buffer.RowBytes, size * 4);
        return result;
    }

    /// <summary>密度变化只调整平铺尺寸，让一个编码像素始终对应一个物理像素。</summary>
    private void OnScalingChanged(object? sender, EventArgs e)
    {
        if (tile != null && host != null) SetTile(tile, host.RenderScaling);
    }

    private void SetTile(WriteableBitmap image, double scale)
    {
        double side = ScreenMarkCodec.TileSize / scale;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
        Background = new ImageBrush(image)
        {
            DestinationRect = new(0, 0, side, side, RelativeUnit.Absolute),
            TileMode = TileMode.Tile,
            Stretch = Stretch.Fill
        };
    }
}
