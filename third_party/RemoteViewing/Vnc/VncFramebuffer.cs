#region License

/*
RemoteViewing VNC Client/Server Library for .NET
Copyright (c) 2013, 2017 James F. Bellinger <http://software.seekye.com/remoteviewing>
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND
ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
*/

#endregion

namespace RemoteViewing.Vnc;

/// <summary>
/// Stores pixel data for a VNC session.
/// </summary>
public class VncFramebuffer : IVncFramebufferSource
{
    /// <summary>
    /// Maximum number of pixels accepted for one framebuffer. This bounds the
    /// 32bpp backing store to 64 MiB and still accommodates dual 4K desktops.
    /// </summary>
    public const int MaximumPixelCount = 16 * 1024 * 1024;

    /// <summary>
    /// Maximum bytes in a framebuffer when represented as 32bpp pixels.
    /// </summary>
    internal const int MaximumPixelBufferBytes = MaximumPixelCount * sizeof(int);

    private int[] _pixels;

    /// <summary>
    /// Initializes a new instance of the <see cref="VncFramebuffer"/> class.
    /// </summary>
    /// <param name="name">The framebuffer name. Many VNC clients set their titlebar to this name.</param>
    /// <param name="width">The framebuffer width.</param>
    /// <param name="height">The framebuffer height.</param>
    public VncFramebuffer(string name, int width, int height)
    {
        Throw.If.Null(name, "name");
        int pixelCount = ValidateDimensions(width, height);

        Name = name; Width = width; Height = height;
        SyncRoot = new object();

        _pixels = new int[pixelCount];
    }

    internal static int ValidateDimensions(int width, int height)
    {
        VncStream.Require(width > 0 && height > 0,
            "The remote framebuffer dimensions must be positive.", VncFailureReason.SanityCheckFailed);

        long pixelCount = (long)width * height;
        VncStream.Require(pixelCount <= MaximumPixelCount,
            $"The remote framebuffer exceeds the supported limit of {MaximumPixelCount:N0} pixels.",
            VncFailureReason.SanityCheckFailed);

        return (int)pixelCount;
    }

    internal static int GetPixelBufferByteCount(int width, int height, int bytesPerPixel)
    {
        int pixelCount = ValidateDimensions(width, height);
        VncStream.Require(bytesPerPixel is >= 1 and <= sizeof(int),
            "The remote pixel format has an unsupported bytes-per-pixel size.", VncFailureReason.UnsupportedPixelFormat);

        long byteCount = (long)pixelCount * bytesPerPixel;
        VncStream.Require(byteCount <= MaximumPixelBufferBytes,
            "The remote pixel data exceeds the supported framebuffer memory limit.", VncFailureReason.SanityCheckFailed);

        return (int)byteCount;
    }

    /// <summary>
    /// Sets the color of a single pixel.
    /// </summary>
    /// <param name="x">The X coordinate of the pixel.</param>
    /// <param name="y">The Y coordinate of the pixel.</param>
    /// <param name="color">The RGB color of the pixel.</param>
    public void SetPixel(int x, int y, int color)
    {
        lock (SyncRoot)
        {
            Throw.If.False((uint)x < (uint)Width, "x");
            Throw.If.False((uint)y < (uint)Height, "y");

            GetPixels()[y * Width + x] = color;
        }
    }

    /// <summary>
    /// Returns the values underlying this framebuffer.
    /// </summary>
    /// <returns>The framebuffer pixels.</returns>
    public int[] GetPixels()
    {
        return _pixels;
    }

    /// <summary>
    /// The framebuffer name. Many VNC clients set their titlebar to this name.
    /// </summary>
    public string Name { get; private set; }

    /// <summary>
    /// The framebuffer synchronization object.
    ///
    /// Lock this before reading the framebuffer to avoid tearing artifacts.
    /// </summary>
    public object SyncRoot { get; private set; }

    /// <summary>
    /// The framebuffer width.
    /// </summary>
    public int Width { get; private set; }

    /// <summary>
    /// The framebuffer height.
    /// </summary>
    public int Height { get; private set; }

    VncFramebuffer IVncFramebufferSource.Capture()
    {
        return this;
    }
}
