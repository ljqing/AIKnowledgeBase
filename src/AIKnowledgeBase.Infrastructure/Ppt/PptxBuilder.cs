namespace AIKnowledgeBase.Infrastructure.Ppt;

using AIKnowledgeBase.Core;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

/// <summary>
/// 基于 OpenXML SDK 的 .pptx 排版引擎：16:9 宽屏，自动生成封面、目录、正文、参考资料与结束页。
/// 页面全部由显式图形与文本框组成，不依赖模板文件，输出的 .pptx 可用 PowerPoint / WPS / Keynote 打开。
/// </summary>
public static class PptxBuilder
{
    private const long SlideWidth = 12192000;
    private const long SlideHeight = 6858000;
    private const string LatinFont = "Segoe UI";
    private const string EastAsiaFont = "Microsoft YaHei";

    /// <summary>把大纲排版写成 .pptx 文件，返回文件中的幻灯片总数。</summary>
    public static int Create(PptOutline outline, string filePath)
    {
        ArgumentNullException.ThrowIfNull(outline);
        if (outline.Slides.Count == 0)
            throw new InvalidOperationException(Texts.Get("ppt.error.emptyOutput"));

        var palette = PptThemes.Resolve(outline.Theme);
        var language = PptOutput.NormalizeLanguage(outline.Language);
        var labels = DeckLabels.For(language);
        var deckTitle = string.IsNullOrWhiteSpace(outline.Title)
            ? Texts.GetIn(language, "ppt.tool.defaultTitle")
            : outline.Title.Trim();

        var fullPath = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        using var document = PresentationDocument.Create(fullPath, PresentationDocumentType.Presentation);
        var presentationPart = document.PresentationPart ?? document.AddPresentationPart();

        var masterPart = presentationPart.AddNewPart<SlideMasterPart>();
        var layoutPart = masterPart.AddNewPart<SlideLayoutPart>();
        var themePart = masterPart.AddNewPart<ThemePart>();
        themePart.Theme = new A.Theme(BuildThemeXml(palette));

        layoutPart.SlideLayout = new P.SlideLayout(
            new P.CommonSlideData(CreateEmptyShapeTree()),
            new P.ColorMapOverride(new A.MasterColorMapping()))
        {
            Type = P.SlideLayoutValues.Blank,
            Preserve = true
        };
        layoutPart.AddPart(masterPart);

        masterPart.SlideMaster = new P.SlideMaster(
            new P.CommonSlideData(CreateEmptyShapeTree()),
            CreateColorMap(),
            new P.SlideLayoutIdList(new P.SlideLayoutId
            {
                Id = 2147483649U,
                RelationshipId = masterPart.GetIdOfPart(layoutPart)
            }));
        themePart.Theme.Save();
        layoutPart.SlideLayout.Save();
        masterPart.SlideMaster.Save();

        var presPropsPart = presentationPart.AddNewPart<PresentationPropertiesPart>();
        presPropsPart.PresentationProperties = new P.PresentationProperties();

        var slideIdList = new P.SlideIdList();
        presentationPart.Presentation = new P.Presentation(
            new P.SlideMasterIdList(new P.SlideMasterId
            {
                Id = 2147483648U,
                RelationshipId = presentationPart.GetIdOfPart(masterPart)
            }),
            slideIdList,
            new P.SlideSize
            {
                Cx = (int)SlideWidth,
                Cy = (int)SlideHeight,
                Type = P.SlideSizeValues.Screen16x9
            },
            new P.NotesSize { Cx = 6858000, Cy = 9144000 },
            new P.DefaultTextStyle(
                new A.DefaultParagraphProperties(new A.DefaultRunProperties { FontSize = 1800 })));

        uint nextSlideId = 256U;
        var total = 0;

        void AddSlide(SlideCanvas canvas)
        {
            var slidePart = presentationPart.AddNewPart<SlidePart>();
            slidePart.Slide = new P.Slide(
                new P.CommonSlideData(canvas.BuildShapeTree()),
                new P.ColorMapOverride(new A.MasterColorMapping()));
            slidePart.AddPart(layoutPart);
            slidePart.Slide.Save();
            slideIdList.Append(new P.SlideId
            {
                Id = nextSlideId++,
                RelationshipId = presentationPart.GetIdOfPart(slidePart)
            });
            total++;
        }

        AddSlide(BuildCover(deckTitle, outline.Subtitle, palette, labels));
        if (outline.Slides.Count > 0)
            AddSlide(BuildAgenda(outline.Slides, palette, labels));

        for (var i = 0; i < outline.Slides.Count; i++)
        {
            var slide = outline.Slides[i];
            AddSlide(BuildContentSlide(
                palette, deckTitle, slide.Title, slide.Bullets,
                (i + 1).ToString("00"), total + 1));
        }

        if (outline.Sources.Count > 0)
        {
            var sources = outline.Sources.Take(10).ToList();
            AddSlide(BuildContentSlide(
                palette, deckTitle, labels.Sources, sources, labels.SourcesKicker, total + 1));
        }

        AddSlide(BuildClosing(deckTitle, palette, labels));
        presentationPart.Presentation.Save();
        return total;
    }

    private static SlideCanvas BuildCover(
        string deckTitle, string subtitle, PptThemePalette palette, DeckLabels labels)
    {
        var canvas = new SlideCanvas();
        canvas.Rect(0, 0, 13.333, 7.5, palette.PrimaryHex);
        canvas.Ellipse(11.0, -1.1, 3.3, 3.3, palette.PrimarySoftHex);
        canvas.Ellipse(11.35, 5.05, 2.4, 2.4, palette.PrimarySoftHex);
        canvas.Ellipse(12.1, 1.0, 0.62, 0.62, palette.AccentHex);

        canvas.Rect(0.85, 2.0, 0.1, 1.95, palette.AccentHex);
        canvas.Text(1.22, 1.86, 8.5, 0.34, "AI PRESENTATION", 12,
            palette.OnPrimaryMutedHex, bold: true);
        var titleSize = FitFontSize(deckTitle, 10.4, 2.15,
            new[] { 44.0, 40, 36, 32, 28, 24 }, 3);
        canvas.Text(1.15, 2.33, 10.5, 2.15, deckTitle, titleSize, palette.OnPrimaryHex,
            bold: true, anchor: A.TextAnchoringTypeValues.Bottom);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            canvas.Rect(1.2, 4.72, 1.1, 0.05, palette.AccentHex);
            var subtitleSize = FitFontSize(subtitle, 9.6, 0.95,
                new[] { 20.0, 18, 16, 14 }, 2);
            canvas.Text(1.2, 4.92, 9.8, 0.95, subtitle, subtitleSize, palette.OnPrimaryMutedHex);
        }
        canvas.Text(1.2, 6.6, 6.5, 0.3, labels.Credit, 10, palette.OnPrimaryMutedHex);
        return canvas;
    }

    private static SlideCanvas BuildAgenda(
        IReadOnlyList<PptSlide> slides, PptThemePalette palette, DeckLabels labels)
    {
        var canvas = new SlideCanvas();
        canvas.Rect(0, 0, 13.333, 7.5, palette.BackgroundHex);
        canvas.Rect(0, 0, 4.15, 7.5, palette.PrimaryHex);
        canvas.Ellipse(-1.25, 5.1, 3.4, 3.4, palette.PrimarySoftHex);

        canvas.Text(0.74, 1.9, 3.0, 0.34, labels.AgendaKicker, 12, palette.AccentHex, bold: true);
        canvas.Rect(0.76, 2.38, 0.8, 0.06, palette.AccentHex);
        canvas.Text(0.72, 2.6, 3.1, 1.1, labels.Agenda, 38, palette.OnPrimaryHex, bold: true);

        var twoColumn = slides.Count > 8;
        var rows = twoColumn ? (slides.Count + 1) / 2 : slides.Count;
        var columnWidth = twoColumn ? 3.72 : 7.9;
        var rowHeight = Math.Min(0.66, 5.95 / Math.Max(rows, 1));
        var baseSize = rows > 10 ? 13.0 : rows > 7 ? 14.5 : 16.0;

        for (var i = 0; i < slides.Count; i++)
        {
            var column = twoColumn && i >= rows ? 1 : 0;
            var row = twoColumn && i >= rows ? i - rows : i;
            var x = column == 0 ? 4.85 : 8.78;
            var y = 0.9 + row * rowHeight;

            canvas.Text(x, y, 0.55, 0.34, (i + 1).ToString("00"), baseSize - 2.5,
                palette.AccentHex, bold: true);
            var title = slides[i].Title;
            var titleSize = FitFontSize(title, columnWidth - 0.65, rowHeight - 0.08,
                new[] { baseSize, baseSize - 1.5, baseSize - 3.0 }, 1);
            canvas.Text(x + 0.62, y - 0.03, columnWidth - 0.65, rowHeight - 0.05,
                title, titleSize, palette.TextHex, anchor: A.TextAnchoringTypeValues.Center);
            if (row < rows - 1 || twoColumn)
            {
                canvas.Rect(x + 0.62, y + rowHeight - 0.06, columnWidth - 0.8, 0.012,
                    palette.SurfaceHex);
            }
        }
        return canvas;
    }

    private static SlideCanvas BuildContentSlide(
        PptThemePalette palette, string deckTitle, string title,
        IReadOnlyList<string> bullets, string kicker, int pageNumber)
    {
        var canvas = new SlideCanvas();
        canvas.Rect(0, 0, 13.333, 7.5, palette.BackgroundHex);
        canvas.Rect(0, 0, 0.16, 7.5, palette.PrimaryHex);
        canvas.Rect(11.95, 0.6, 0.58, 0.08, palette.AccentHex);

        canvas.Text(0.82, 0.54, 4.0, 0.3, kicker, 12, palette.AccentHex, bold: true);
        var titleSize = FitFontSize(title, 10.9, 0.95,
            new[] { 30.0, 28, 26, 24, 22, 20 }, 2);
        canvas.Text(0.8, 0.86, 11.0, 0.95, title, titleSize, palette.TextHex,
            bold: true, anchor: A.TextAnchoringTypeValues.Bottom);
        canvas.Rect(0.82, 1.92, 0.85, 0.055, palette.AccentHex);

        if (bullets.Count > 0)
        {
            const double textX = 1.22;
            const double textWidth = 11.15;
            const double availableHeight = 4.25;
            var sizes = new[] { 22.0, 20, 18, 16, 14, 12 };
            double chosenSize = sizes[^1];
            double chosenGap = 0.11;
            var lineHeights = new List<double>(bullets.Count);

            foreach (var size in sizes)
            {
                var lineHeight = size * 1.36 / 72.0;
                var gap = size >= 20 ? 0.18 : size >= 16 ? 0.13 : 0.1;
                var unitsPerLine = textWidth * 144.0 / size;
                var heights = new List<double>(bullets.Count);
                double totalHeight = 0;
                foreach (var bullet in bullets)
                {
                    var lines = Math.Max(1, (int)Math.Ceiling(EstimateUnits(bullet) / unitsPerLine));
                    var blockHeight = lines * lineHeight;
                    heights.Add(blockHeight);
                    totalHeight += blockHeight + gap;
                }
                totalHeight = Math.Max(0, totalHeight - gap);
                if (totalHeight <= availableHeight)
                {
                    chosenSize = size;
                    chosenGap = gap;
                    lineHeights = heights;
                    break;
                }
                chosenSize = size;
                chosenGap = gap;
                lineHeights = heights;
            }

            var lineHeightChosen = chosenSize * 1.36 / 72.0;
            var y = 2.2;
            for (var i = 0; i < bullets.Count; i++)
            {
                var markerY = y + (lineHeightChosen - 0.095) / 2 + 0.02;
                canvas.Ellipse(0.92, markerY, 0.095, 0.095, palette.AccentHex);
                canvas.Text(textX, y, textWidth, lineHeights[i] + 0.12, bullets[i],
                    chosenSize, palette.TextHex);
                y += lineHeights[i] + chosenGap;
            }
        }

        canvas.Rect(0.82, 6.86, 11.9, 0.012, palette.SurfaceHex);
        canvas.Text(0.82, 6.94, 8.8, 0.28, deckTitle, 9, palette.MutedHex);
        canvas.Text(11.7, 6.94, 0.9, 0.28, pageNumber.ToString("00"), 9.5,
            palette.AccentHex, bold: true, align: A.TextAlignmentTypeValues.Right);
        return canvas;
    }

    private static SlideCanvas BuildClosing(
        string deckTitle, PptThemePalette palette, DeckLabels labels)
    {
        var canvas = new SlideCanvas();
        canvas.Rect(0, 0, 13.333, 7.5, palette.PrimaryHex);
        canvas.Ellipse(11.0, -1.1, 3.3, 3.3, palette.PrimarySoftHex);
        canvas.Ellipse(-1.05, 5.25, 2.7, 2.7, palette.PrimarySoftHex);
        canvas.Ellipse(12.0, 1.1, 0.58, 0.58, palette.AccentHex);

        canvas.Rect(1.15, 2.52, 0.95, 0.08, palette.AccentHex);
        canvas.Text(1.15, 2.78, 10.2, 1.35, labels.Thanks, 48, palette.OnPrimaryHex, bold: true);
        canvas.Text(1.18, 4.28, 10.0, 0.6, labels.ThanksSubtitle, 20, palette.OnPrimaryMutedHex);
        canvas.Text(1.18, 6.6, 10.5, 0.3, deckTitle, 10, palette.OnPrimaryMutedHex);
        return canvas;
    }

    private static P.ShapeTree CreateEmptyShapeTree()
    {
        var tree = new P.ShapeTree(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                new P.NonVisualGroupShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(
                new A.TransformGroup(
                    new A.Offset { X = 0L, Y = 0L },
                    new A.Extents { Cx = SlideWidth, Cy = SlideHeight },
                    new A.ChildOffset { X = 0L, Y = 0L },
                    new A.ChildExtents { Cx = SlideWidth, Cy = SlideHeight })));
        return tree;
    }

    private static P.ColorMap CreateColorMap() => new()
    {
        Background1 = A.ColorSchemeIndexValues.Light1,
        Text1 = A.ColorSchemeIndexValues.Dark1,
        Background2 = A.ColorSchemeIndexValues.Light2,
        Text2 = A.ColorSchemeIndexValues.Dark2,
        Accent1 = A.ColorSchemeIndexValues.Accent1,
        Accent2 = A.ColorSchemeIndexValues.Accent2,
        Accent3 = A.ColorSchemeIndexValues.Accent3,
        Accent4 = A.ColorSchemeIndexValues.Accent4,
        Accent5 = A.ColorSchemeIndexValues.Accent5,
        Accent6 = A.ColorSchemeIndexValues.Accent6,
        Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
        FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink
    };

    private static string BuildThemeXml(PptThemePalette p) => $"""
        <a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" name="AIKB">
          <a:themeElements>
            <a:clrScheme name="AIKB">
              <a:dk1><a:srgbClr val="{p.TextHex}"/></a:dk1>
              <a:lt1><a:srgbClr val="{p.BackgroundHex}"/></a:lt1>
              <a:dk2><a:srgbClr val="{p.PrimaryHex}"/></a:dk2>
              <a:lt2><a:srgbClr val="{p.SurfaceHex}"/></a:lt2>
              <a:accent1><a:srgbClr val="{p.AccentHex}"/></a:accent1>
              <a:accent2><a:srgbClr val="{p.PrimaryHex}"/></a:accent2>
              <a:accent3><a:srgbClr val="{p.MutedHex}"/></a:accent3>
              <a:accent4><a:srgbClr val="{p.PrimarySoftHex}"/></a:accent4>
              <a:accent5><a:srgbClr val="{p.SurfaceHex}"/></a:accent5>
              <a:accent6><a:srgbClr val="{p.BackgroundHex}"/></a:accent6>
              <a:hlink><a:srgbClr val="{p.AccentHex}"/></a:hlink>
              <a:folHlink><a:srgbClr val="{p.PrimaryHex}"/></a:folHlink>
            </a:clrScheme>
            <a:fontScheme name="AIKB">
              <a:majorFont>
                <a:latin typeface="{LatinFont}"/>
                <a:ea typeface="{EastAsiaFont}"/>
                <a:cs typeface="{LatinFont}"/>
              </a:majorFont>
              <a:minorFont>
                <a:latin typeface="{LatinFont}"/>
                <a:ea typeface="{EastAsiaFont}"/>
                <a:cs typeface="{LatinFont}"/>
              </a:minorFont>
            </a:fontScheme>
            <a:fmtScheme name="AIKB">
              <a:fillStyleLst>
                <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
                <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
                <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
              </a:fillStyleLst>
              <a:lnStyleLst>
                <a:ln w="6350" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/><a:miter lim="800000"/></a:ln>
                <a:ln w="12700" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/><a:miter lim="800000"/></a:ln>
                <a:ln w="19050" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/><a:miter lim="800000"/></a:ln>
              </a:lnStyleLst>
              <a:effectStyleLst>
                <a:effectStyle><a:effectLst/></a:effectStyle>
                <a:effectStyle><a:effectLst/></a:effectStyle>
                <a:effectStyle><a:effectLst/></a:effectStyle>
              </a:effectStyleLst>
              <a:bgFillStyleLst>
                <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
                <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
                <a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
              </a:bgFillStyleLst>
            </a:fmtScheme>
          </a:themeElements>
        </a:theme>
        """;

    private static double FitFontSize(
        string text, double widthIn, double heightIn, IReadOnlyList<double> candidates, int maxLines)
    {
        foreach (var size in candidates)
        {
            var unitsPerLine = Math.Max(widthIn * 144.0 / size, 1);
            var lines = Math.Max(1, (int)Math.Ceiling(EstimateUnits(text) / unitsPerLine));
            var needed = lines * size * 1.3 / 72.0;
            if (lines <= maxLines && needed <= heightIn)
                return size;
        }
        return candidates[^1];
    }

    private static double EstimateUnits(string text)
    {
        double units = 0;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
                units += 0.6;
            else if (ch >= 0x2E80)
                units += 2.0;
            else if (char.IsUpper(ch) || char.IsDigit(ch))
                units += 1.15;
            else
                units += 0.95;
        }
        return Math.Max(units, 1);
    }

    private static long Emu(double inches) => (long)Math.Round(inches * 914400);

    private static string NormalizeHex(string hex) => hex.Trim().TrimStart('#').ToUpperInvariant();

    private sealed record DeckLabels(
        string Agenda, string AgendaKicker, string Thanks, string ThanksSubtitle,
        string Sources, string SourcesKicker, string Credit)
    {
        public static DeckLabels For(string language) => new(
            Texts.GetIn(language, "ppt.deck.agenda"),
            Texts.GetIn(language, "ppt.deck.agendaKicker"),
            Texts.GetIn(language, "ppt.deck.thanks"),
            Texts.GetIn(language, "ppt.deck.thanksSubtitle"),
            Texts.GetIn(language, "ppt.deck.sources"),
            Texts.GetIn(language, "ppt.deck.sourcesKicker"),
            Texts.GetIn(language, "ppt.deck.credit"));
    }

    private sealed class SlideCanvas
    {
        private readonly List<OpenXmlElement> _shapes = new();
        private uint _nextId = 2;

        public void Rect(double x, double y, double w, double h, string fillHex)
            => AddShape("Rectangle", x, y, w, h, fillHex, null, A.ShapeTypeValues.Rectangle, null);

        public void Ellipse(double x, double y, double w, double h, string fillHex)
            => AddShape("Ellipse", x, y, w, h, fillHex, null, A.ShapeTypeValues.Ellipse, null);

        public void Text(
            double x, double y, double w, double h, string text, double fontSizePt,
            string colorHex, bool bold = false,
            A.TextAlignmentTypeValues? align = null,
            A.TextAnchoringTypeValues? anchor = null)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            var body = CreateTextBody(
                text, fontSizePt, colorHex, bold,
                align ?? A.TextAlignmentTypeValues.Left,
                anchor ?? A.TextAnchoringTypeValues.Top);
            AddShape("TextBox", x, y, w, h, null, null, A.ShapeTypeValues.Rectangle, body);
        }

        private void AddShape(
            string name, double x, double y, double w, double h,
            string? fillHex, string? lineHex, A.ShapeTypeValues preset, P.TextBody? body)
        {
            var id = _nextId++;
            var shapeProperties = new P.ShapeProperties(
                new A.Transform2D(
                    new A.Offset { X = Emu(x), Y = Emu(y) },
                    new A.Extents { Cx = Emu(w), Cy = Emu(h) }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = preset });
            shapeProperties.Append(fillHex is null
                ? new A.NoFill()
                : new A.SolidFill(new A.RgbColorModelHex { Val = NormalizeHex(fillHex) }));
            shapeProperties.Append(lineHex is null
                ? new A.Outline(new A.NoFill())
                : new A.Outline(new A.SolidFill(new A.RgbColorModelHex { Val = NormalizeHex(lineHex) })) { Width = 12700 });

            var shape = new P.Shape(
                new P.NonVisualShapeProperties(
                    new P.NonVisualDrawingProperties { Id = id, Name = $"{name} {id}" },
                    new P.NonVisualShapeDrawingProperties(),
                    new P.ApplicationNonVisualDrawingProperties()),
                shapeProperties);
            if (body is not null)
                shape.Append(body);
            _shapes.Add(shape);
        }

        public P.ShapeTree BuildShapeTree()
        {
            var tree = CreateEmptyShapeTree();
            foreach (var shape in _shapes)
                tree.Append(shape);
            return tree;
        }
    }

    private static P.TextBody CreateTextBody(
        string text, double fontSizePt, string colorHex, bool bold,
        A.TextAlignmentTypeValues alignment, A.TextAnchoringTypeValues anchor)
    {
        var runProperties = new A.RunProperties
        {
            FontSize = (int)Math.Round(fontSizePt * 100),
            Bold = bold
        };
        runProperties.Append(
            new A.SolidFill(new A.RgbColorModelHex { Val = NormalizeHex(colorHex) }),
            new A.LatinFont { Typeface = LatinFont },
            new A.EastAsianFont { Typeface = EastAsiaFont },
            new A.ComplexScriptFont { Typeface = LatinFont });

        var bodyProperties = new A.BodyProperties
        {
            Wrap = A.TextWrappingValues.Square,
            Anchor = anchor,
            LeftInset = 0,
            RightInset = 0,
            TopInset = 0,
            BottomInset = 0
        };
        bodyProperties.Append(new A.NoAutoFit());

        return new P.TextBody(
            bodyProperties,
            new A.ListStyle(),
            new A.Paragraph(
                new A.ParagraphProperties { Alignment = alignment },
                new A.Run(runProperties, new A.Text { Text = text })));
    }
}
