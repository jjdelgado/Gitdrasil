#:package SkiaSharp@3.119.0
#:package SkiaSharp.NativeAssets.Win32@3.119.0
#:property PublishAot=false
#:property TreatWarningsAsErrors=false

// Draws the Gitdrasil icon: a world tree whose nine worlds are commits on its branches and roots.
// Usage: dotnet run tools/make-icon.cs -- src/Gitdrasil.App/Assets
using SkiaSharp;

var outDir = args[0];
int[] sizes = [16, 20, 24, 32, 48, 64, 128, 256];
var pngs = sizes.Select(s => s == 256 ? Render(s) : Dib(Render(s))).ToList(); // older Windows code reads only 256 as PNG
using (var w = new BinaryWriter(File.Create(Path.Combine(outDir, "gitdrasil.ico"))))
{
    w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
    var offset = 6 + 16 * sizes.Length;
    for (var i = 0; i < sizes.Length; i++)
    {
        var b = (byte)(sizes[i] == 256 ? 0 : sizes[i]);
        w.Write(b); w.Write(b); w.Write((short)0); w.Write((short)1); w.Write((short)32);
        w.Write(pngs[i].Length); w.Write(offset);
        offset += pngs[i].Length;
    }
    pngs.ForEach(w.Write);
}
File.WriteAllBytes(Path.Combine(outDir, "gitdrasil.png"), Render(512));

// Classic icon frame: 32-bit bottom-up BGRA bitmap followed by an (unused) 1-bit mask.
static byte[] Dib(byte[] png)
{
    using var bmp = SKBitmap.Decode(png);
    int n = bmp.Width, maskStride = (n + 31) / 32 * 4;
    using var ms = new MemoryStream();
    using var w = new BinaryWriter(ms);
    w.Write(40); w.Write(n); w.Write(n * 2); w.Write((short)1); w.Write((short)32);
    w.Write(0); w.Write(n * n * 4 + maskStride * n);
    w.Write(0); w.Write(0); w.Write(0); w.Write(0);
    for (var y = n - 1; y >= 0; y--)
        for (var x = 0; x < n; x++)
        {
            var p = bmp.GetPixel(x, y); // straight alpha
            w.Write(p.Blue); w.Write(p.Green); w.Write(p.Red); w.Write(p.Alpha);
        }
    w.Write(new byte[maskStride * n]);
    return ms.ToArray();
}

static byte[] Render(int size)
{
    // Drawn on a 1024 grid, oversampled 4x. Small sizes drop detail and get thicker limbs.
    var small = size <= 32;
    var fat = small ? 1.75f : size <= 64 ? 1.3f : 1f;
    var big = Math.Max(size * 4, 256);
    using var surface = SKSurface.Create(new SKImageInfo(big, big, SKColorType.Rgba8888, SKAlphaType.Premul));
    var c = surface.Canvas;
    c.Scale(big / 1024f);

    var plate = new SKRoundRect(new SKRect(16, 16, 1008, 1008), 220);
    using (var p = new SKPaint { IsAntialias = true, Shader = SKShader.CreateRadialGradient(new(512, 380), 720,
        [new SKColor(0x1F, 0x5E, 0x5A), new SKColor(0x0E, 0x2B, 0x38), new SKColor(0x08, 0x12, 0x1E)], [0, .55f, 1], SKShaderTileMode.Clamp) })
        c.DrawRoundRect(plate, p);
    c.Save();
    c.ClipRoundRect(plate, antialias: true);

    if (!small)
    {
        var rnd = new Random(9);
        using var star = new SKPaint { IsAntialias = true };
        for (var i = 0; i < 70; i++)
        {
            star.Color = new SKColor(220, 255, 240, (byte)rnd.Next(40, 150));
            c.DrawCircle(rnd.Next(50, 974), rnd.Next(50, 974), 1.5f + (float)rnd.NextDouble() * 3, star);
        }
        using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 9, Color = new SKColor(0xE9, 0xC4, 0x6A, 110) };
        c.DrawCircle(512, 512, 430, ring);
        // rune-like ticks around the ring
        for (var i = 0; i < 36; i++)
        {
            c.Save(); c.RotateDegrees(i * 10, 512, 512);
            c.DrawLine(512, 82, 512 + (i % 3 - 1) * 10, 106, ring);
            c.Restore();
        }
    }

    using (var glow = new SKPaint { IsAntialias = true, Shader = SKShader.CreateRadialGradient(new(512, 350), 380,
        [new SKColor(0x5F, 0xF0, 0xA8, 120), new SKColor(0x5F, 0xF0, 0xA8, 0)], SKShaderTileMode.Clamp) })
        c.DrawCircle(512, 350, 380, glow);

    using var bark = new SKPaint { IsAntialias = true, Shader = SKShader.CreateLinearGradient(new(512, 160), new(512, 900),
        [new SKColor(0xFF, 0xE9, 0xA8), new SKColor(0xE9, 0xB9, 0x5A), new SKColor(0xA8, 0x6A, 0x2E)], [0, .5f, 1], SKShaderTileMode.Clamp) };

    // trunk: two strands that cross, so it looks woven
    Limb(512, 790, 560, 650, 470, 560, 512, 330, 92, 40);
    Limb(470, 800, 540, 660, 470, 600, 530, 470, 58, 44);
    Limb(554, 800, 484, 660, 554, 600, 494, 470, 58, 44);
    Limb(512, 350, 512, 300, 512, 260, 512, 190, 40, 16);
    foreach (var m in new[] { -1, 1 })
    {
        Limb(512, 560, 512 + m * 90, 490, 512 + m * 240, 530, 512 + m * 330, 430, 54, 16); // low bough
        Limb(512, 440, 512 + m * 50, 350, 512 + m * 190, 370, 512 + m * 235, 245, 46, 15); // high bough
        if (!small)
        {
            Limb(512 + m * 190, 505, 512 + m * 250, 500, 512 + m * 250, 420, 512 + m * 225, 385, 24, 9);
            Limb(512 + m * 110, 372, 512 + m * 140, 320, 512 + m * 110, 270, 512 + m * 110, 235, 24, 9);
            Limb(512 + m * 240, 512, 512 + m * 310, 540, 512 + m * 330, 560, 512 + m * 350, 545, 20, 8);
        }
        Limb(512, 740, 512 + m * 50, 850, 512 + m * 190, 730, 512 + m * 290, 775, 62, 16); // roots
        Limb(512, 760, 512 + m * 20, 890, 512 + m * 90, 820, 512 + m * 150, 890, 56, 14);
        if (!small) Limb(512 + m * 165, 775, 512 + m * 220, 790, 512 + m * 230, 840, 512 + m * 275, 850, 22, 8);
    }

    if (!small) // leaves along the crown
    {
        var rnd = new Random(4);
        using var leaf = new SKPaint { IsAntialias = true };
        for (var i = 0; i < 210; i++)
        {
            double a = Math.PI * (1.06 + .88 * rnd.NextDouble()), r = 110 + 250 * Math.Sqrt(rnd.NextDouble());
            float x = 512 + (float)(Math.Cos(a) * r), y = 500 + (float)(Math.Sin(a) * r * .95);
            leaf.Color = new[] { new SKColor(0x7C, 0xF2, 0xA4), new SKColor(0x3F, 0xCB, 0x8B), new SKColor(0x27, 0xA0, 0x7A), new SKColor(0xC9, 0xF7, 0x8A) }[rnd.Next(4)].WithAlpha((byte)rnd.Next(120, 225));
            c.Save(); c.Translate(x, y); c.RotateDegrees(rnd.Next(360));
            using var b = new LeafShape();
            c.DrawPath(b.Leaf(13 + rnd.Next(13)), leaf);
            c.Restore();
        }
    }

    // nine worlds: one at the top, four on the boughs, four at the roots
    var green = new SKColor(0x86, 0xF7, 0xA8); var blue = new SKColor(0x74, 0xD8, 0xFF); var ember = new SKColor(0xFF, 0x9E, 0x5E);
    Node(512, 180, 46, new SKColor(0xFF, 0xF1, 0xB8));
    foreach (var m in new[] { -1, 1 })
    {
        Node(512 + m * 335, 420, 42, green);
        Node(512 + m * 238, 235, 42, green);
        Node(512 + m * 298, 778, 36, m < 0 ? blue : ember);
        if (!small) Node(512 + m * 155, 895, 34, m < 0 ? blue : ember);
    }
    c.Restore();

    using var full = surface.Snapshot();
    using var bmp = SKBitmap.FromImage(full);
    using var scaled = bmp.Resize(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    using var data = scaled.Encode(SKEncodedImageFormat.Png, 100);
    return data.ToArray();

    void Node(float x, float y, float r, SKColor col)
    {
        r *= small ? 1.6f : fat;
        using var g = new SKPaint { IsAntialias = true, Shader = SKShader.CreateRadialGradient(new(x, y), r * 2.2f, [col.WithAlpha(150), col.WithAlpha(0)], SKShaderTileMode.Clamp) };
        c.DrawCircle(x, y, r * 2.2f, g);
        using var p = new SKPaint { IsAntialias = true, Color = col };
        c.DrawCircle(x, y, r, p);
        if (small) return;
        p.Color = new SKColor(0x0B, 0x24, 0x30);
        c.DrawCircle(x, y, r * .56f, p);
    }

    // A cubic curve drawn as overlapping discs of shrinking width.
    void Limb(float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3, float w0, float w1)
    {
        for (var i = 0; i <= 400; i++)
        {
            float t = i / 400f, u = 1 - t;
            float x = u * u * u * x0 + 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t * x3;
            float y = u * u * u * y0 + 3 * u * u * t * y1 + 3 * u * t * t * y2 + t * t * t * y3;
            c.DrawCircle(x, y, (w0 + (w1 - w0) * t) / 2 * fat, bark);
        }
    }
}

sealed class LeafShape : IDisposable
{
    private readonly SKPath _p = new();
    public SKPath Leaf(float s)
    {
        _p.MoveTo(-s, 0); _p.QuadTo(0, -s * .75f, s, 0); _p.QuadTo(0, s * .75f, -s, 0); _p.Close();
        return _p;
    }
    public void Dispose() => _p.Dispose();
}
