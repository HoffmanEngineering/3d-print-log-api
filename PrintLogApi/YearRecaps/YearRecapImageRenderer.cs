using System.Globalization;
using System.Text;
using SkiaSharp;

namespace PrintLogApi.YearRecaps;

public enum RecapImageKind
{
    /// <summary>1080×1920 PNG, for stories and downloads.</summary>
    Story,

    /// <summary>1200×630 JPEG, for link previews.</summary>
    Social,
}

/// <summary>What a share image shows. <see cref="FeaturedImage"/> is the encoded photo, already checked for visibility.</summary>
public sealed record RecapImageModel(
    string DisplayName,
    int Year,
    string PersonaKey,
    string PersonaTitle,
    int PrintCount,
    double PrintHours,
    double FilamentMeters,
    IReadOnlyList<PaletteEntry> Palette,
    byte[]? FeaturedImage);

/// <summary>
/// Draws the year recap (Sliced) share images (spec §9) with SkiaSharp: a brand gradient, the persona
/// art, "{Year}, Sliced" and the display name, three headline stats, the palette strip, the
/// featured photo cropped to cover when there is one, and the wordmark. Every optional part may
/// be missing. Text that does not fit is shrunk, then cut with an ellipsis.
/// </summary>
public static class YearRecapImageRenderer
{
    public const int StoryWidth = 1080;
    public const int StoryHeight = 1920;
    public const int SocialWidth = 1200;
    public const int SocialHeight = 630;
    public const int SocialJpegQuality = 85;

    /// <summary>
    /// Part of the cached image's blob name (<see cref="YearRecapImageStore"/>). Bump it whenever
    /// the drawn text or layout changes, or images already in blob storage keep the old look.
    /// </summary>
    public const string LayoutVersion = "sliced-1";

    private const string Wordmark = "3dprintlog.com";

    private static readonly SKColor Top = SKColor.Parse("#1A237E");
    private static readonly SKColor Middle = SKColor.Parse("#3F51B5");
    private static readonly SKColor Bottom = SKColor.Parse("#5C3BC4");
    private static readonly SKColor Accent = SKColor.Parse("#8C9EFF");
    private static readonly SKColor Soft = new(255, 255, 255, 190);

    private static readonly Lazy<SKTypeface> Regular = new(() => LoadFont("Roboto-Regular.ttf"));
    private static readonly Lazy<SKTypeface> Bold = new(() => LoadFont("Roboto-Bold.ttf"));

    // Noto Sans covers Latin, Greek and Cyrillic. CJK, Arabic and other scripts are not bundled (a
    // CJK font is ~10 MB per weight); a name in them is drawn as the anonymous maker instead.
    private static readonly Lazy<SKTypeface> NotoRegular = new(() => LoadFont("NotoSans-Regular.ttf"));
    private static readonly Lazy<SKTypeface> NotoBold = new(() => LoadFont("NotoSans-Bold.ttf"));

    /// <summary>The fallback circle's color per persona, drawn only if a persona's bundled art is missing.</summary>
    private static readonly Dictionary<string, SKColor> PersonaColors = new(StringComparer.Ordinal)
    {
        [PersonaRules.PrintFarm] = SKColor.Parse("#FF7043"),
        [PersonaRules.NightShift] = SKColor.Parse("#AB47BC"),
        [PersonaRules.Marathoner] = SKColor.Parse("#26A69A"),
        [PersonaRules.PrototypeMachine] = SKColor.Parse("#FFCA28"),
        [PersonaRules.MaterialPurist] = SKColor.Parse("#8D6E63"),
        [PersonaRules.RainbowMaker] = SKColor.Parse("#EC407A"),
        [PersonaRules.ComebackKid] = SKColor.Parse("#66BB6A"),
        [PersonaRules.Maker] = SKColor.Parse("#42A5F5"),
    };

    public static byte[] Render(RecapImageModel m, RecapImageKind kind)
    {
        var (width, height) = kind == RecapImageKind.Story ? (StoryWidth, StoryHeight) : (SocialWidth, SocialHeight);
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        DrawBackground(canvas, width, height);

        m = m with
        {
            DisplayName = string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName : Drawable(m.DisplayName) ?? PublicYearRecapService.UnnamedMaker,
            PersonaTitle = Drawable(m.PersonaTitle) ?? Drawable(PersonaRules.Title(m.PersonaKey)) ?? "",
        };

        // Decoded at about the size it is drawn: a 12 MP photo would otherwise cost ~48 MB.
        using var photo = DecodePhoto(m.FeaturedImage, kind == RecapImageKind.Story ? new SKSizeI(900, 520) : new SKSizeI(400, 520));
        if (kind == RecapImageKind.Story)
        {
            DrawStory(canvas, m, photo);
        }
        else
        {
            DrawSocial(canvas, m, photo);
        }

        canvas.Flush();
        using var image = surface.Snapshot();
        using var data = kind == RecapImageKind.Story
            ? image.Encode(SKEncodedImageFormat.Png, 100)
            : image.Encode(SKEncodedImageFormat.Jpeg, SocialJpegQuality);
        return data.ToArray();
    }

    private static void DrawStory(SKCanvas canvas, RecapImageModel m, SKBitmap? photo)
    {
        const float margin = 90;
        const float width = StoryWidth - 2 * margin;
        const float center = StoryWidth / 2f;

        DrawPersona(canvas, m.PersonaKey, m.PersonaTitle, center, 300, 170);
        DrawText(canvas, $"{m.Year}, Sliced", center, 620, width, 96, bold: true, SKColors.White, SKTextAlign.Center);
        DrawText(canvas, m.DisplayName, center, 710, width, 56, bold: false, Soft, SKTextAlign.Center);
        DrawText(canvas, m.PersonaTitle, center, 800, width, 60, bold: true, Accent, SKTextAlign.Center);

        var stats = Stats(m);
        float paletteTop;
        if (photo is not null)
        {
            DrawPhoto(canvas, photo, new SKRect(margin, 870, StoryWidth - margin, 1390), 36);
            var column = width / 3;
            for (var i = 0; i < stats.Length; i++)
            {
                var x = margin + column * i + column / 2;
                DrawText(canvas, stats[i].Value, x, 1530, column - 20, 84, bold: true, SKColors.White, SKTextAlign.Center);
                DrawText(canvas, stats[i].Label, x, 1590, column - 20, 38, bold: false, Soft, SKTextAlign.Center);
            }
            paletteTop = 1660;
        }
        else
        {
            for (var i = 0; i < stats.Length; i++)
            {
                var y = 1010 + i * 190;
                DrawText(canvas, stats[i].Value, center, y, width, 120, bold: true, SKColors.White, SKTextAlign.Center);
                DrawText(canvas, stats[i].Label, center, y + 62, width, 44, bold: false, Soft, SKTextAlign.Center);
            }
            paletteTop = 1610;
        }

        DrawPalette(canvas, m.Palette, new SKRect(margin, paletteTop, StoryWidth - margin, paletteTop + 70));
        DrawText(canvas, Wordmark, center, StoryHeight - 80, width, 44, bold: true, SKColors.White, SKTextAlign.Center);
    }

    private static void DrawSocial(SKCanvas canvas, RecapImageModel m, SKBitmap? photo)
    {
        const float margin = 56;
        var right = photo is null ? SocialWidth - margin : 700f;
        var width = right - margin;

        DrawPersona(canvas, m.PersonaKey, m.PersonaTitle, margin + 62, margin + 62, 62);
        DrawText(canvas, $"{m.Year}, Sliced", margin + 150, margin + 56, right - margin - 150, 52, bold: true, SKColors.White, SKTextAlign.Left);
        DrawText(canvas, m.DisplayName, margin + 150, margin + 108, right - margin - 150, 34, bold: false, Soft, SKTextAlign.Left);
        DrawText(canvas, m.PersonaTitle, margin, 262, width, 44, bold: true, Accent, SKTextAlign.Left);

        var stats = Stats(m);
        var column = width / 3;
        for (var i = 0; i < stats.Length; i++)
        {
            var x = margin + column * i;
            DrawText(canvas, stats[i].Value, x, 370, column - 16, 62, bold: true, SKColors.White, SKTextAlign.Left);
            DrawText(canvas, stats[i].Label, x, 412, column - 16, 28, bold: false, Soft, SKTextAlign.Left);
        }

        DrawPalette(canvas, m.Palette, new SKRect(margin, 462, right, 500));
        DrawText(canvas, Wordmark, margin, SocialHeight - margin, width, 30, bold: true, SKColors.White, SKTextAlign.Left);

        if (photo is not null)
        {
            DrawPhoto(canvas, photo, new SKRect(750, margin, SocialWidth - margin, SocialHeight - margin), 28);
        }
    }

    internal static (string Value, string Label)[] Stats(RecapImageModel m)
    {
        var hours = Math.Round(Math.Max(0, m.PrintHours), MidpointRounding.AwayFromZero);
        return
        [
            (m.PrintCount.ToString("N0", CultureInfo.InvariantCulture), m.PrintCount == 1 ? "print" : "prints"),
            (hours.ToString("N0", CultureInfo.InvariantCulture), hours == 1 ? "hour" : "hours"),
            m.FilamentMeters >= 1000
                ? ((m.FilamentMeters / 1000).ToString("0.0", CultureInfo.InvariantCulture), "km of filament")
                : (Math.Round(Math.Max(0, m.FilamentMeters), MidpointRounding.AwayFromZero).ToString("N0", CultureInfo.InvariantCulture), "m of filament"),
        ];
    }

    private static void DrawBackground(SKCanvas canvas, int width, int height)
    {
        using var shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0), new SKPoint(width * 0.35f, height),
            [Top, Middle, Bottom], [0f, 0.55f, 1f], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader, IsAntialias = true };
        canvas.DrawRect(0, 0, width, height, paint);
    }

    /// <summary>The persona's bundled 512x512 art, or, for an unknown key, a colored circle with its initial.</summary>
    private static void DrawPersona(SKCanvas canvas, string key, string title, float cx, float cy, float radius)
    {
        using var art = LoadPersona(key);
        var rect = new SKRect(cx - radius, cy - radius, cx + radius, cy + radius);
        if (art is not null)
        {
            using var paint = new SKPaint { IsAntialias = true };
            using var image = SKImage.FromBitmap(art);
            canvas.DrawImage(image, rect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
            return;
        }

        using var fill = new SKPaint { Color = PersonaColors.GetValueOrDefault(key, PersonaColors[PersonaRules.Maker]), IsAntialias = true };
        canvas.DrawCircle(cx, cy, radius, fill);
        using var ring = new SKPaint { Color = new SKColor(255, 255, 255, 220), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = radius * 0.06f };
        canvas.DrawCircle(cx, cy, radius * 0.97f, ring);

        var initial = title.Replace("The ", "", StringComparison.Ordinal).Trim();
        initial = initial.Length > 0 ? initial[..1].ToUpperInvariant() : "M";
        using var font = new SKFont(Bold.Value, radius * 1.1f);
        font.MeasureText(initial, out var bounds);
        using var text = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(initial, cx, cy - bounds.MidY, SKTextAlign.Center, font, text);
    }

    /// <summary>Equal-width bars weighted by grams: each color's share of the strip is its share of the palette's grams.</summary>
    private static void DrawPalette(SKCanvas canvas, IReadOnlyList<PaletteEntry> palette, SKRect rect)
    {
        var entries = palette.Where(p => p.Grams > 0 && SKColor.TryParse(p.Hex, out _)).ToList();
        if (entries.Count == 0)
        {
            return;
        }

        var total = entries.Sum(p => p.Grams);
        canvas.Save();
        using (var clip = new SKRoundRect(rect, rect.Height / 2))
        {
            canvas.ClipRoundRect(clip, antialias: true);
        }

        var x = rect.Left;
        foreach (var entry in entries)
        {
            var w = (float)(rect.Width * entry.Grams / total);
            using var paint = new SKPaint { Color = SKColor.Parse(entry.Hex), IsAntialias = true };
            canvas.DrawRect(x, rect.Top, w + 1, rect.Height, paint);
            x += w;
        }

        canvas.Restore();
        using var border = new SKPaint { Color = new SKColor(255, 255, 255, 140), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3 };
        canvas.DrawRoundRect(rect, rect.Height / 2, rect.Height / 2, border);
    }

    /// <summary>The photo scaled to cover <paramref name="rect"/> and center-cropped, in a rounded frame.</summary>
    private static void DrawPhoto(SKCanvas canvas, SKBitmap photo, SKRect rect, float corner)
    {
        var scale = Math.Max(rect.Width / photo.Width, rect.Height / photo.Height);
        var sw = rect.Width / scale;
        var sh = rect.Height / scale;
        var source = new SKRect((photo.Width - sw) / 2, (photo.Height - sh) / 2, (photo.Width + sw) / 2, (photo.Height + sh) / 2);

        canvas.Save();
        using (var clip = new SKRoundRect(rect, corner))
        {
            canvas.ClipRoundRect(clip, antialias: true);
        }

        using var image = SKImage.FromBitmap(photo);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawImage(image, source, rect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        canvas.Restore();

        using var border = new SKPaint { Color = new SKColor(255, 255, 255, 200), IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 4 };
        canvas.DrawRoundRect(rect, corner, corner, border);
    }

    /// <summary>One line of text, shrunk to fit <paramref name="maxWidth"/> (down to 60%), then cut with an ellipsis.</summary>
    private static void DrawText(SKCanvas canvas, string text, float x, float baseline, float maxWidth, float size, bool bold, SKColor color, SKTextAlign align)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (Drawable(text) is not { } drawable)
        {
            return;
        }

        text = drawable;
        var typeface = TypefaceFor(text, bold);
        using var font = new SKFont(typeface, size) { Subpixel = true };
        while (font.MeasureText(text) > maxWidth && font.Size > size * 0.6f)
        {
            font.Size -= 2;
        }

        if (font.MeasureText(text) > maxWidth)
        {
            // Cut whole text elements, so a surrogate pair or a letter with its accent never splits.
            var elements = TextElements(text);
            var count = elements.Count;
            while (count > 1 && font.MeasureText(string.Concat(elements.Take(count)) + "…") > maxWidth)
            {
                count--;
            }
            text = string.Concat(elements.Take(count)).TrimEnd() + "…";
        }

        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, x, baseline, align, font, paint);
    }

    /// <summary>
    /// Roboto when it has every glyph, else Noto Sans. Only bundled fonts: the App Service image
    /// has no fonts of its own, so a system fallback would draw boxes there and not on a dev machine.
    /// </summary>
    internal static SKTypeface TypefaceFor(string text, bool bold)
    {
        var roboto = bold ? Bold.Value : Regular.Value;
        return roboto.ContainsGlyphs(text) ? roboto : bold ? NotoBold.Value : NotoRegular.Value;
    }

    /// <summary>
    /// <paramref name="text"/> as the bundled fonts can draw it: symbols they have no glyph for
    /// (emoji, their joiners and variation selectors) are dropped; null when a letter or digit
    /// still has no glyph (a script that is not bundled) or nothing is left.
    /// </summary>
    internal static string? Drawable(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var kept = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            // Joiners and other invisible format characters: nothing to draw, and left behind by
            // a dropped emoji they would make a name of nothing look like a name.
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                continue;
            }

            if (Regular.Value.ContainsGlyph(rune.Value) || NotoRegular.Value.ContainsGlyph(rune.Value))
            {
                kept.Append(rune.ToString());
                continue;
            }

            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                    or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                    or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber:
                    return null;
            }
        }

        var result = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return result.Length == 0 ? null : result;
    }

    private static List<string> TextElements(string text)
    {
        var elements = new List<string>();
        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            elements.Add(e.GetTextElement());
        }

        return elements;
    }

    /// <summary>
    /// The photo, or null when there is none or it does not decode: a broken photo leaves the card
    /// without one rather than failing it. Stored print images are already upright (the upload
    /// pipeline applies the EXIF orientation and drops the tag).
    /// </summary>
    internal static SKBitmap? DecodePhoto(byte[]? bytes, SKSizeI target)
    {
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        using var codec = SKCodec.Create(new SKMemoryStream(bytes));
        if (codec is null)
        {
            return null;
        }

        // The codec decodes JPEG at 1/2, 1/4 or 1/8 directly; ask for the smallest of those that
        // still covers the target, so the crop is never upscaled.
        var info = codec.Info;
        var scale = Math.Min(1f, Math.Max((float)target.Width / info.Width, (float)target.Height / info.Height));
        var size = codec.GetScaledDimensions(scale);
        if (size.Width < target.Width && size.Height < target.Height)
        {
            size = info.Size;
        }

        var bitmap = new SKBitmap(info.WithSize(size).WithColorType(SKColorType.Rgba8888).WithAlphaType(SKAlphaType.Premul));
        var result = codec.GetPixels(bitmap.Info, bitmap.GetPixels());
        if (result is SKCodecResult.Success or SKCodecResult.IncompleteInput)
        {
            return bitmap;
        }

        // A size the codec cannot produce directly: decode in full and let the draw scale it.
        bitmap.Dispose();
        return SKBitmap.Decode(codec);
    }

    private static SKTypeface LoadFont(string file)
    {
        using var stream = typeof(YearRecapImageRenderer).Assembly.GetManifestResourceStream($"PrintLogApi.Assets.Fonts.{file}")
            ?? throw new InvalidOperationException($"Font {file} is not embedded.");
        return SKTypeface.FromStream(stream) ?? throw new InvalidOperationException($"Font {file} did not load.");
    }

    private static SKBitmap? LoadPersona(string key)
    {
        using var stream = typeof(YearRecapImageRenderer).Assembly.GetManifestResourceStream($"PrintLogApi.Assets.YearRecap.personas.{key}.png");
        return stream is null ? null : SKBitmap.Decode(stream);
    }
}
