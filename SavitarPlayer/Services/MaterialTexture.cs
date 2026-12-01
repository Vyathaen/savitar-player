using System;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SavitarPlayer.Services;

/// <summary>
/// The materials a theme can wear: real surfaces rather than a flat colour. Each
/// one is a tileable 512 px square generated the way <see cref="GlassTexture"/>
/// makes its pane - deterministic noise, wrap-around sampling, light and shade
/// instead of a printed pattern - so a theme ships no image for NOTICE.txt to
/// carry and the texture costs a few tens of milliseconds once per theme install.
///
/// Every tile is deliberately dark: the interface writes light text on it, and a
/// pale material (sand, snow) has to be dimmed to the point where a label still
/// reads. The material is the surface *under* the panels, never the lettering.
/// </summary>
public static class MaterialTexture
{
    public const int TileSize = 512;

    private const int Seed = 20261128;

    /// <summary>The tile for a material name, or null for "none" and for a name
    /// this build does not ship (the caller logs the miss).</summary>
    public static BitmapSource? Create(string? material)
    {
        var name = MaterialCatalog.Normalize(material);
        if (name is null)
            return null;

        var pixels = new byte[TileSize * TileSize * 4];
        var random = new Random(Seed);

        switch (name)
        {
            case "wood": Wood(pixels, random); break;
            case "sand": Sand(pixels, random); break;
            case "snow": Snow(pixels, random); break;
            case "leaves": Leaves(pixels, random); break;
            case "spring": Spring(pixels, random); break;
            case "carbon": Carbon(pixels, random); break;
            case "metal": Metal(pixels, random); break;
            case "anime": Anime(pixels, random); break;
            default: return null;
        }

        var stride = TileSize * 4;
        var image = BitmapSource.Create(TileSize, TileSize, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        image.Freeze();
        return image;
    }

    // ---------------------------------------------------------------- wood

    /// <summary>
    /// Sawn oak: long grain running left to right, the grain lines bending round
    /// the knots, and two plank seams across the tile so a repeated surface still
    /// reads as boards rather than as one endless sheet.
    /// </summary>
    private static void Wood(byte[] pixels, Random random)
    {
        var warp = Noise(TileSize, 5, random);
        var fine = Noise(TileSize, 23, random);
        var knots = Noise(TileSize, 2, random);

        for (var y = 0; y < TileSize; y++)
        {
            for (var x = 0; x < TileSize; x++)
            {
                var i = y * TileSize + x;
                // Grain runs along x: the bands are a function of y, bent by a slow
                // warp so no two lines are parallel.
                var g = y + 34.0 * (warp[i] - 0.5) + 7.0 * (fine[i] - 0.5);
                var ring = Math.Sin(g * 0.34) * 0.5 + 0.5;
                var tight = Math.Pow(ring, 2.6);

                // Knots: where the slow field peaks, the grain pulls in and darkens.
                var knot = Math.Max(0, knots[i] - 0.74) * 3.2;

                var light = 0.52 + 0.30 * tight + 0.14 * (fine[i] - 0.5) - 0.55 * knot;
                var r = 74 * light + 12;
                var g2 = 47 * light + 8;
                var b = 30 * light + 5;

                // The seams between boards: a dark 2 px gap every quarter tile.
                var seam = Math.Min(y % 128, 128 - (y % 128));
                if (seam < 2)
                {
                    var edge = seam == 0 ? 0.35 : 0.62;
                    r *= edge; g2 *= edge; b *= edge;
                }

                Set(pixels, i, r, g2, b);
            }
        }
    }

    // ---------------------------------------------------------------- sand

    /// <summary>
    /// Wind-blown sand: soft dunes as broad shading, fine ripples running across
    /// them, and a scatter of grains that catch the light.
    /// </summary>
    private static void Sand(byte[] pixels, Random random)
    {
        var dunes = Noise(TileSize, 3, random);
        var ripple = Noise(TileSize, 26, random);
        var grain = new Random(Seed + 7);

        for (var y = 0; y < TileSize; y++)
        {
            for (var x = 0; x < TileSize; x++)
            {
                var i = y * TileSize + x;
                // Ripples ride the dune field: the crests bend with it.
                var r = Math.Sin((x * 0.5 + y * 0.16 + dunes[i] * 90.0)) * 0.5 + 0.5;
                var crest = Math.Pow(r, 5.0);

                var light = 0.42 + 0.30 * dunes[i] + 0.22 * crest + 0.06 * (ripple[i] - 0.5);
                var red = 168 * light + 20;
                var green = 141 * light + 16;
                var blue = 96 * light + 12;

                if (grain.NextDouble() > 0.992)
                {
                    red += 26; green += 24; blue += 18;
                }

                Set(pixels, i, red, green, blue);
            }
        }
    }

    // ---------------------------------------------------------------- snow

    /// <summary>
    /// Snow: drifting white with the blue a shadowed drift goes, ice crystals that
    /// spark, and a faint bluish haze in the hollows.
    /// </summary>
    private static void Snow(byte[] pixels, Random random)
    {
        var drift = Noise(TileSize, 4, random);
        var crisp = Noise(TileSize, 30, random);
        var sparkle = new Random(Seed + 11);

        for (var y = 0; y < TileSize; y++)
        {
            for (var x = 0; x < TileSize; x++)
            {
                var i = y * TileSize + x;

                // Lit from above: the crest of each drift is white, the trough
                // picks up the sky's blue. Dimmed hard - snow is the brightest
                // material and the interface writes light text on it, so the tile
                // is a night drift, not a noon one.
                var h = 0.55 * drift[i] + 0.45 * crisp[i];
                var light = 0.22 + 0.40 * h;
                var red = 190 * light + 22;
                var green = 203 * light + 24;
                var blue = 219 * light + 28;

                if (sparkle.NextDouble() > 0.9975)
                {
                    red = 245; green = 249; blue = 255;
                }

                Set(pixels, i, red, green, blue);
            }
        }
    }

    // ---------------------------------------------------------------- fall leaves

    /// <summary>
    /// Fall: a dark forest floor with drifted leaves - ochre, rust and a few still
    /// gold - each with a midrib and a rim of its own shadow, so they read as lying
    /// on the surface rather than as spots of colour.
    /// </summary>
    private static void Leaves(byte[] pixels, Random random)
    {
        Fill(pixels, 26, 17, 11);

        var floor = Noise(TileSize, 8, random);
        for (var i = 0; i < pixels.Length / 4; i++)
        {
            var light = 0.55 + 0.55 * floor[i];
            Scale(pixels, i, light);
        }

        var leaves = new Random(Seed + 23);
        for (var leaf = 0; leaf < 210; leaf++)
        {
            var cx = leaves.Next(TileSize);
            var cy = leaves.Next(TileSize);
            var length = 9 + leaves.Next(17);
            var width = length * (0.34 + leaves.NextDouble() * 0.22);
            var angle = leaves.NextDouble() * Math.PI;

            var tint = leaves.Next(5);
            var (r, g, b) = tint switch
            {
                0 => (0x8E, 0x44, 0x18),
                1 => (0xB2, 0x62, 0x24),
                2 => (0x6E, 0x35, 0x12),
                3 => (0xC9, 0x8A, 0x3C),
                _ => (0x93, 0x6B, 0x2C)
            };
            var shade = 0.55 + leaves.NextDouble() * 0.55;

            DrawLeaf(pixels, cx, cy, length, width, angle, r * shade, g * shade, b * shade);
        }
    }

    private static void DrawLeaf(byte[] pixels, double cx, double cy, double length,
        double width, double angle, double r, double g, double b)
    {
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        var half = length * 0.5;
        var reach = (int)Math.Ceiling(half + width);

        for (var dy = -reach; dy <= reach; dy++)
        {
            for (var dx = -reach; dx <= reach; dx++)
            {
                // Into the leaf's own frame: along its length, across it.
                var along = dx * cos + dy * sin;
                var across = -dx * sin + dy * cos;

                var t = along / half;
                if (t <= -1 || t >= 1)
                    continue;

                // A pointed oval: half-width tapers to zero at both tips.
                var taper = Math.Sqrt(Math.Max(0, 1 - t * t));
                var limit = width * taper;
                var distance = Math.Abs(across) / Math.Max(limit, 0.001);
                if (distance > 1)
                    continue;

                var x = (int)(((cx + dx) % TileSize + TileSize) % TileSize);
                var y = (int)(((cy + dy) % TileSize + TileSize) % TileSize);
                var i = y * TileSize + x;

                // The midrib and the shading toward the rim.
                var rib = Math.Abs(across) < 0.9 ? 0.72 : 1.0;
                var rim = 0.72 + 0.28 * (1 - distance);
                var light = rib * rim;

                Set(pixels, i, r * light, g * light, b * light);
            }
        }
    }

    // ---------------------------------------------------------------- spring

    /// <summary>
    /// Spring: dark undergrowth with blades of new grass and small leaves, in the
    /// greens of the first warm week rather than in a lawn's flat colour.
    /// </summary>
    private static void Spring(byte[] pixels, Random random)
    {
        Fill(pixels, 15, 26, 13);

        var moss = Noise(TileSize, 6, random);
        for (var i = 0; i < pixels.Length / 4; i++)
        {
            var light = 0.6 + 0.8 * moss[i];
            Scale(pixels, i, light);
        }

        var blades = new Random(Seed + 31);
        for (var blade = 0; blade < 900; blade++)
        {
            var x0 = blades.Next(TileSize);
            var y0 = blades.Next(TileSize);
            var length = 8 + blades.Next(26);
            var lean = (blades.NextDouble() - 0.5) * 0.9;
            var shade = 0.5 + blades.NextDouble() * 0.7;
            var tint = blades.Next(3);
            var (r, g, b) = tint switch
            {
                0 => (0x46, 0x86, 0x38),
                1 => (0x6B, 0xAC, 0x4C),
                _ => (0x9B, 0xC7, 0x64)
            };

            for (var step = 0; step < length; step++)
            {
                var x = (int)(x0 + lean * step) % TileSize;
                var y = (y0 - step + TileSize) % TileSize;
                if (x < 0)
                    x += TileSize;

                var fade = 1.0 - (double)step / length * 0.55;
                SetLinear(pixels, y * TileSize + x, r * shade * fade, g * shade * fade, b * shade * fade, 0.75);
            }
        }

        // A few flowers: tiny warm dots, the only non-green in the tile.
        var flowers = new Random(Seed + 41);
        for (var flower = 0; flower < 70; flower++)
        {
            var x = flowers.Next(TileSize);
            var y = flowers.Next(TileSize);
            var warm = flowers.Next(3);
            var (r, g, b) = warm switch
            {
                0 => (0xE8, 0xD9, 0x8A),
                1 => (0xF0, 0xC8, 0xD6),
                _ => (0xD8, 0xE8, 0xF0)
            };
            Dot(pixels, x, y, 1, r, g, b, 0.8);
        }
    }

    // ---------------------------------------------------------------- carbon

    /// <summary>
    /// Carbon fibre: a 2x2 twill weave, each tow a bundle of strands running along
    /// its own axis, with the sheen alternating between the two directions the way
    /// a woven sheet catches the light.
    /// </summary>
    private static void Carbon(byte[] pixels, Random random)
    {
        const int cell = 16;
        var fibre = Noise(TileSize, 64, random);

        for (var y = 0; y < TileSize; y++)
        {
            for (var x = 0; x < TileSize; x++)
            {
                var i = y * TileSize + x;
                var cx = x / cell;
                var cy = y / cell;

                // Twill: over two, under two, offset by a row.
                var over = ((cx + cy) % 4) < 2;
                var across = over ? y % cell : x % cell;
                var along = over ? x : y;

                var strand = Math.Sin(across * 0.9) * 0.5 + 0.5;
                var sheen = Math.Sin(along * 0.06 + (over ? 0 : 1.7)) * 0.5 + 0.5;
                var grain = fibre[i];

                var light = 0.26 + 0.42 * strand * (0.55 + 0.45 * sheen) + 0.18 * grain;
                var r = 34 * light + 5;
                var g = 36 * light + 5;
                var b = 40 * light + 6;

                Set(pixels, i, r, g, b);
            }
        }
    }

    // ---------------------------------------------------------------- metal

    /// <summary>
    /// Brushed steel: long horizontal strokes, a broad specular band across the
    /// sheet, faint panel seams and a rivet at the corner of each panel.
    /// </summary>
    private static void Metal(byte[] pixels, Random random)
    {
        var streak = Noise(TileSize, 128, random);
        var broad = Noise(TileSize, 3, random);

        for (var y = 0; y < TileSize; y++)
        {
            for (var x = 0; x < TileSize; x++)
            {
                var i = y * TileSize + x;

                // Brushing runs along x, so the noise is stretched along it: sample
                // the fine field with a long x period, short in y.
                var fine = streak[((y * 3) % TileSize) * TileSize + x];
                var band = broad[i];

                var light = 0.42 + 0.34 * fine + 0.40 * Math.Pow(band, 1.6);
                var r = 118 * light + 22;
                var g = 124 * light + 23;
                var b = 132 * light + 24;

                // Panel seams every quarter tile, and a rivet just inside each one.
                var seamY = Math.Min(y % 256, 256 - (y % 256));
                var seamX = Math.Min(x % 256, 256 - (x % 256));
                if (seamY < 2 || seamX < 2)
                {
                    r *= 0.55; g *= 0.55; b *= 0.55;
                }

                var rivet = Math.Sqrt(Math.Pow(x % 256 - 14, 2) + Math.Pow(y % 256 - 14, 2));
                if (rivet < 3.4)
                {
                    var k = rivet < 1.6 ? 1.35 : 0.7;
                    r *= k; g *= k; b *= k;
                }

                Set(pixels, i, r, g, b);
            }
        }
    }

    // ---------------------------------------------------------------- anime

    /// <summary>
    /// Anime: a dusk gradient of violet into rose, diagonal speed lines and a
    /// sprinkle of four-point stars - the vocabulary of a title card, kept quiet
    /// enough to sit under the interface.
    /// </summary>
    private static void Anime(byte[] pixels, Random random)
    {
        var stars = new Random(Seed + 53);

        for (var y = 0; y < TileSize; y++)
        {
            for (var x = 0; x < TileSize; x++)
            {
                var i = y * TileSize + x;
                var t = (double)y / TileSize;

                // Violet at the top, a rose horizon at two thirds, night again below.
                var rose = Math.Exp(-Math.Pow((t - 0.62) * 3.1, 2));
                var r = 30 + 88 * rose;
                var g = 22 + 30 * rose;
                var b = 56 + 44 * rose;

                // Speed lines: thin, diagonal, brighter toward the light.
                var line = Math.Sin((x * 0.75 + y * 0.5) * 0.42) * 0.5 + 0.5;
                var streak = Math.Pow(line, 22.0) * (0.35 + 0.4 * rose);
                r += 60 * streak; g += 26 * streak; b += 70 * streak;

                Set(pixels, i, r, g, b);
            }
        }

        for (var star = 0; star < 90; star++)
        {
            var x = stars.Next(TileSize);
            var y = stars.Next(TileSize);
            var size = 1 + stars.Next(2);
            var tint = stars.Next(2) == 0 ? (0xFF, 0xE6, 0xF4) : (0x9B, 0xE8, 0xFF);

            Dot(pixels, x, y, size, tint.Item1, tint.Item2, tint.Item3, 0.85);
            if (size > 1)
            {
                Dot(pixels, x - size, y, 1, tint.Item1, tint.Item2, tint.Item3, 0.4);
                Dot(pixels, x + size, y, 1, tint.Item1, tint.Item2, tint.Item3, 0.4);
                Dot(pixels, x, y - size, 1, tint.Item1, tint.Item2, tint.Item3, 0.4);
                Dot(pixels, x, y + size, 1, tint.Item1, tint.Item2, tint.Item3, 0.4);
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>A tileable field of value noise in 0..1, drawn at the given cell
    /// count and sampled bilinearly with wrap-around, so the tile meets itself.</summary>
    private static double[] Noise(int size, int cells, Random random)
    {
        var lattice = new double[cells * cells];
        for (var i = 0; i < lattice.Length; i++)
            lattice[i] = random.NextDouble();

        var field = new double[size * size];
        var step = (double)cells / size;

        for (var y = 0; y < size; y++)
        {
            var fy = y * step;
            var y0 = (int)fy % cells;
            var y1 = (y0 + 1) % cells;
            var ty = fy - Math.Floor(fy);
            ty = ty * ty * (3 - 2 * ty);

            for (var x = 0; x < size; x++)
            {
                var fx = x * step;
                var x0 = (int)fx % cells;
                var x1 = (x0 + 1) % cells;
                var tx = fx - Math.Floor(fx);
                tx = tx * tx * (3 - 2 * tx);

                var top = lattice[y0 * cells + x0] * (1 - tx) + lattice[y0 * cells + x1] * tx;
                var bottom = lattice[y1 * cells + x0] * (1 - tx) + lattice[y1 * cells + x1] * tx;
                field[y * size + x] = top * (1 - ty) + bottom * ty;
            }
        }

        return field;
    }

    private static void Fill(byte[] pixels, int r, int g, int b)
    {
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = (byte)b;
            pixels[i + 1] = (byte)g;
            pixels[i + 2] = (byte)r;
            pixels[i + 3] = 255;
        }
    }

    private static void Scale(byte[] pixels, int index, double light)
    {
        var at = index * 4;
        pixels[at + 0] = (byte)Math.Clamp(pixels[at + 0] * light, 0, 255);
        pixels[at + 1] = (byte)Math.Clamp(pixels[at + 1] * light, 0, 255);
        pixels[at + 2] = (byte)Math.Clamp(pixels[at + 2] * light, 0, 255);
    }

    private static void Set(byte[] pixels, int index, double r, double g, double b)
    {
        var at = index * 4;
        pixels[at + 0] = (byte)Math.Clamp(b, 0, 255);
        pixels[at + 1] = (byte)Math.Clamp(g, 0, 255);
        pixels[at + 2] = (byte)Math.Clamp(r, 0, 255);
        pixels[at + 3] = 255;
    }

    private static void SetLinear(byte[] pixels, int index, double r, double g, double b, double alpha)
    {
        var at = index * 4;
        var a = alpha;
        pixels[at + 0] = (byte)Math.Clamp(pixels[at + 0] * (1 - a) + b * a, 0, 255);
        pixels[at + 1] = (byte)Math.Clamp(pixels[at + 1] * (1 - a) + g * a, 0, 255);
        pixels[at + 2] = (byte)Math.Clamp(pixels[at + 2] * (1 - a) + r * a, 0, 255);
    }

    private static void Dot(byte[] pixels, int cx, int cy, int radius, int r, int g, int b, double alpha)
    {
        for (var dy = -radius; dy <= radius; dy++)
        {
            for (var dx = -radius; dx <= radius; dx++)
            {
                var x = ((cx + dx) % TileSize + TileSize) % TileSize;
                var y = ((cy + dy) % TileSize + TileSize) % TileSize;
                SetLinear(pixels, y * TileSize + x, r, g, b, alpha);
            }
        }
    }
}
