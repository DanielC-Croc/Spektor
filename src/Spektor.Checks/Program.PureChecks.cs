using System.IO;
using System.Text;
using Spektor.Controls;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    // Pure services workstream checks: AppSettings.Normalize, EditorMath, EditorDocument,
    // SubtitleCueService/SubtitleLaneMath, M3uPlaylist, AudioFilters, TitleStateService,
    // ExportPresetsService, StoryboardPlan/FramePreviewService.
    private static async Task PureServicesChecks()
    {
        PureSettingsChecks();
        PureEditorMathChecks();
        PureEditorDocumentChecks();
        PureEditorHistoryChecks();
        PureEditorLayerChecks();
        PureSubtitleChecks();
        PureM3uChecks();
        PureAudioChecks();
        await PureTitleStateChecks().ConfigureAwait(false);
        await PureExportPresetChecks().ConfigureAwait(false);
        await PureStoryboardChecks().ConfigureAwait(false);
        PureHoverPreviewChecks();
    }

    private static void PureSettingsChecks()
    {
        var defaults = new AppSettings();
        defaults.Normalize();
        Equal(300, AudioFilters.VolumeMax, "volume cap constant");
        Equal(typeof(bool), defaults.AlwaysOnTop.GetType(), "always on top type");
        Check(!defaults.AlwaysOnTop, "AlwaysOnTop defaults false");
        Check(defaults.GlobalMediaKeys, "GlobalMediaKeys defaults true");
        Equal("Volume", defaults.WheelOnVideo, "WheelOnVideo default");
        Equal("Seek", defaults.WheelOnTimeline, "WheelOnTimeline default");
        Check(defaults.RememberPlaybackState, "RememberPlaybackState defaults true");
        Equal("Off", defaults.AudioEqPreset, "AudioEqPreset default");
        Check(!defaults.AudioNormalize, "AudioNormalize defaults false");
        Equal("Off", defaults.RepeatMode, "RepeatMode default");
        Check(!defaults.ShuffleQueue, "ShuffleQueue defaults false");
        Check(defaults.ShowSeekPreview, "ShowSeekPreview defaults true");
        Check(defaults.ShowStoryboard, "ShowStoryboard defaults true");
        Equal(YtDlpService.DefaultTimeoutSeconds, defaults.LinkTimeoutSeconds, "LinkTimeoutSeconds defaults to 60");
        Equal(10, defaults.SkipSeconds, "existing skip default unchanged");
        Equal(20, defaults.EditorUndoSteps, "EditorUndoSteps defaults to 20");

        var bad = new AppSettings
        {
            WheelOnVideo = "scroll",
            WheelOnTimeline = "bogus",
            AudioEqPreset = "Metal",
            RepeatMode = "forever",
            SkipSeconds = 999,
            LinkTimeoutSeconds = 9999,
            EditorUndoSteps = 9999,
            PreferredMaxResolution = "720p"
        };
        bad.Normalize();
        Equal("Volume", bad.WheelOnVideo, "bad wheel video falls back");
        Equal("Seek", bad.WheelOnTimeline, "bad wheel timeline falls back");
        Equal("Off", bad.AudioEqPreset, "bad eq falls back");
        Equal("Off", bad.RepeatMode, "bad repeat falls back");
        Equal(60, bad.SkipSeconds, "existing clamp still works");
        Equal(YtDlpService.MaxTimeoutSeconds, bad.LinkTimeoutSeconds, "link timeout clamps high");
        Equal("720p", bad.PreferredMaxResolution, "existing resolution kept");
        Equal(200, bad.EditorUndoSteps, "undo history clamps high");
        var lowTimeout = new AppSettings { LinkTimeoutSeconds = 0 };
        lowTimeout.Normalize();
        Equal(YtDlpService.MinTimeoutSeconds, lowTimeout.LinkTimeoutSeconds, "link timeout clamps low");
        var keptTimeout = new AppSettings { LinkTimeoutSeconds = 75 };
        keptTimeout.Normalize();
        Equal(75, keptTimeout.LinkTimeoutSeconds, "link timeout keeps valid value");
        var lowUndo = new AppSettings { EditorUndoSteps = 0 };
        lowUndo.Normalize();
        Equal(1, lowUndo.EditorUndoSteps, "undo history clamps low");

        var good = new AppSettings
        {
            WheelOnVideo = "seek",
            WheelOnTimeline = "off",
            AudioEqPreset = "bassboost",
            RepeatMode = "all",
            AlwaysOnTop = true,
            ShuffleQueue = true
        };
        good.Normalize();
        Equal("Seek", good.WheelOnVideo, "wheel video normalizes case");
        Equal("Off", good.WheelOnTimeline, "wheel timeline off");
        Equal("BassBoost", good.AudioEqPreset, "eq preset normalizes");
        Equal("All", good.RepeatMode, "repeat normalizes");
        Check(good.AlwaysOnTop && good.ShuffleQueue, "bools kept");
        Equal(RepeatMode.One, RepeatModeExtensions.ParseRepeatMode("one"), "repeat parse helper");
        Equal(RepeatMode.Off, RepeatModeExtensions.ParseRepeatMode("bogus"), "repeat parse fallback");
        Equal("One", RepeatMode.One.ToSettingValue(), "repeat setting value");
    }

    private static void PureEditorMathChecks()
    {
        Equal(100, EditorMath.EvenFloor(101), "even floor");
        Equal(0, EditorMath.EvenFloor(-5), "even floor negative");
        Equal(0, EditorMath.EvenFloor(1), "even floor one");
        Equal(2, EditorMath.EvenRound(1.2), "even round low");
        Equal(4, EditorMath.EvenRound(3.0), "even round midpoint away from zero");
        Equal(1920, EditorMath.EvenRound(1919.6), "even round high");

        var full = EditorMath.FullBox(1920, 1080);
        Equal(new CropBox(0, 0, 1920, 1080), full, "full box");
        Equal(new CropBox(0, 0, 638, 478), EditorMath.FullBox(639, 479), "odd source rounded down");

        var w169 = EditorMath.LargestAspectBox(1920, 1080, CropAspect.Widescreen16x9);
        Equal(new CropBox(0, 0, 1920, 1080), w169, "16:9 on 16:9 source is full frame");
        var v916 = EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16);
        Equal(new CropBox(656, 0, 608, 1080), v916, "9:16 on 16:9 source");
        var sq = EditorMath.LargestAspectBox(1920, 1080, CropAspect.Square1x1);
        Equal(new CropBox(420, 0, 1080, 1080), sq, "1:1 on 16:9 source");
        var w169Small = EditorMath.LargestAspectBox(640, 480, CropAspect.Widescreen16x9);
        Equal(new CropBox(0, 60, 640, 360), w169Small, "16:9 on 4:3 source");
        var v916Small = EditorMath.LargestAspectBox(640, 480, CropAspect.Vertical9x16);
        Equal(new CropBox(184, 0, 270, 480), v916Small, "9:16 on 4:3 source");
        foreach (var box in new[] { v916, sq, w169Small, v916Small })
        {
            Check((box.X & 1) == 0 && (box.Y & 1) == 0 && (box.Width & 1) == 0 && (box.Height & 1) == 0, "aspect boxes are even");
            Check(box.X >= 0 && box.Y >= 0 && box.Right <= 1920 && box.Bottom <= 1200, "aspect boxes stay inside");
        }

        Check(EditorMath.RateMatches(w169, CropAspect.Widescreen16x9), "rate matches 16:9");
        Check(EditorMath.RateMatches(v916, CropAspect.Vertical9x16), "rate matches 9:16");
        Check(EditorMath.RateMatches(v916, CropAspect.Widescreen16x9) == false, "9:16 box is not 16:9");
        Check(!EditorMath.IsFixedAspect(CropAspect.Free) && !EditorMath.IsFixedAspect(CropAspect.Original), "free/original not fixed");
        Equal((16, 9), EditorMath.AspectRatio(CropAspect.Widescreen16x9), "16:9 ratio");
        Equal((0, 0), EditorMath.AspectRatio(CropAspect.Free), "free ratio");

        var original = CropSettings.Default(1920, 1080);
        Check(original.IsDefaultFor(1920, 1080), "default crop is original");
        Check(!original.IsDefaultFor(1280, 720), "default compares to source dims");

        // Chip rules.
        Check(EditorMath.AspectChipEnabled(CropAspect.Original, CropFraming.Crop, CropAspect.Original), "all aspect chips on with Crop");
        Check(EditorMath.AspectChipEnabled(CropAspect.Free, CropFraming.Crop, CropAspect.Original), "Original enabled with Free+Crop");
        Check(!EditorMath.FramingChipEnabled(CropAspect.Original, CropFraming.Crop, CropFraming.BlurFill), "Original disables blur fill");
        Check(!EditorMath.FramingChipEnabled(CropAspect.Free, CropFraming.Crop, CropFraming.BlackBars), "Free disables black bars");
        Check(EditorMath.FramingChipEnabled(CropAspect.Vertical9x16, CropFraming.Crop, CropFraming.BlurFill), "9:16 enables blur fill");
        Check(EditorMath.FramingChipEnabled(CropAspect.Original, CropFraming.Crop, CropFraming.Crop), "Crop always enabled");
        Check(!EditorMath.AspectChipEnabled(CropAspect.Widescreen16x9, CropFraming.BlurFill, CropAspect.Original), "blur fill disables Original");
        Check(!EditorMath.AspectChipEnabled(CropAspect.Widescreen16x9, CropFraming.BlurFill, CropAspect.Free), "blur fill disables Free");
        Check(EditorMath.AspectChipEnabled(CropAspect.Widescreen16x9, CropFraming.BlurFill, CropAspect.Square1x1), "blur fill keeps fixed aspects");

        // ApplyAspect / ApplyFraming rules.
        var toVertical = EditorMath.ApplyAspect(original, CropAspect.Vertical9x16, 1920, 1080);
        Equal(CropAspect.Vertical9x16, toVertical.Aspect, "apply 9:16 aspect");
        Equal(CropFraming.Crop, toVertical.Framing, "apply 9:16 keeps Crop framing");
        Equal(v916, toVertical.Box, "apply 9:16 box");
        var verticalBlur = EditorMath.ApplyFraming(toVertical, CropFraming.BlurFill, 1920, 1080);
        Equal(CropFraming.BlurFill, verticalBlur.Framing, "apply blur fill on fixed aspect");
        Equal(v916, verticalBlur.Box, "blur fill keeps box");
        var blurToOriginal = EditorMath.ApplyAspect(verticalBlur, CropAspect.Original, 1920, 1080);
        Equal(CropAspect.Original, blurToOriginal.Aspect, "Original from blur fill");
        Equal(CropFraming.Crop, blurToOriginal.Framing, "Original forces Crop framing");
        Equal(full, blurToOriginal.Box, "Original resets box");
        var originalToBlur = EditorMath.ApplyFraming(original, CropFraming.BlurFill, 1920, 1080);
        Equal(CropFraming.Crop, originalToBlur.Framing, "blur fill on Original is ignored");
        var toFree = EditorMath.ApplyAspect(toVertical, CropAspect.Free, 1920, 1080);
        Equal(CropAspect.Free, toFree.Aspect, "apply Free");
        Equal(CropFraming.Crop, toFree.Framing, "Free forces Crop");
        Equal(v916, toFree.Box, "Free keeps the fixed box as the starting box");
        var freeToBlur = EditorMath.ApplyFraming(toFree, CropFraming.BlurFill, 1920, 1080);
        Equal(CropFraming.Crop, freeToBlur.Framing, "blur fill on Free is ignored");
        var freeTo169 = EditorMath.ApplyAspect(toFree, CropAspect.Widescreen16x9, 1920, 1080);
        Equal(w169, freeTo169.Box, "free box not matching 16:9 is replaced by the largest 16:9 box");
        var originalToFree = EditorMath.ApplyAspect(original, CropAspect.Free, 1920, 1080);
        Equal(full, originalToFree.Box, "Original to Free starts at full frame");

        // NormalizeCrop repairs states.
        var broken = new CropSettings(CropAspect.Vertical9x16, CropFraming.BlurFill, new CropBox(1, 3, 9999, 17));
        var repaired = EditorMath.NormalizeCrop(broken, 1920, 1080);
        Check(EditorMath.RateMatches(repaired.Box, CropAspect.Vertical9x16), "normalize repairs a broken aspect box");
        Check(repaired.Box.X >= 0 && repaired.Box.Y >= 0 && repaired.Box.Right <= 1920 && repaired.Box.Bottom <= 1080, "normalize keeps box in source");
        var normalizedOriginal = EditorMath.NormalizeCrop(new CropSettings(CropAspect.Original, CropFraming.BlackBars, new CropBox(10, 10, 20, 20)), 1920, 1080);
        Equal(CropFraming.Crop, normalizedOriginal.Framing, "normalize Original forces Crop");
        Equal(full, normalizedOriginal.Box, "normalize Original resets box");

        // ClampToSource.
        var clamped = EditorMath.ClampToSource(new CropBox(-5, 1079, 5000, 5000), 1920, 1080);
        Equal(new CropBox(0, 0, 1920, 1080), clamped, "oversized box clamps to source");
        var tiny = EditorMath.ClampToSource(new CropBox(1900, 1060, 4, 4), 1920, 1080);
        Check(tiny.Width >= 16 && tiny.Height >= 16 && tiny.Right <= 1920 && tiny.Bottom <= 1080, "tiny box grows to minimum inside source");
        Check((tiny.X & 1) == 0 && (tiny.Y & 1) == 0 && (tiny.Width & 1) == 0 && (tiny.Height & 1) == 0, "clamped box is even");

        // Hit test.
        var hitBox = new CropBox(100, 100, 200, 100);
        Equal(CropHandle.TopLeft, EditorMath.HitTest(hitBox, 102, 101, 1920, 1080, 10), "hit top-left");
        Equal(CropHandle.BottomRight, EditorMath.HitTest(hitBox, 299, 200, 1920, 1080, 10), "hit bottom-right");
        Equal(CropHandle.Top, EditorMath.HitTest(hitBox, 200, 99, 1920, 1080, 10), "hit top edge");
        Equal(CropHandle.Left, EditorMath.HitTest(hitBox, 102, 150, 1920, 1080, 10), "hit left edge");
        Equal(CropHandle.Move, EditorMath.HitTest(hitBox, 200, 150, 1920, 1080, 10), "hit inside moves");
        Equal(CropHandle.None, EditorMath.HitTest(hitBox, 500, 500, 1920, 1080, 10), "hit outside");

        // ConstrainBox: move.
        var moved = EditorMath.ConstrainBox(hitBox, CropAspect.Free, CropHandle.Move, 1000, 500, 1920, 1080);
        Equal(hitBox.Width, moved.Width, "move keeps width");
        Equal(hitBox.Height, moved.Height, "move keeps height");
        Check(Math.Abs((moved.X + moved.Width / 2.0) - 1000) <= 2 && Math.Abs((moved.Y + moved.Height / 2.0) - 500) <= 2, "move centers on the pointer");
        var movedEdge = EditorMath.ConstrainBox(hitBox, CropAspect.Free, CropHandle.Move, -500, -500, 1920, 1080);
        Equal(new CropBox(0, 0, 200, 100), movedEdge, "move clamps at the top-left corner");

        // ConstrainBox: free resize.
        var freeRight = EditorMath.ConstrainBox(hitBox, CropAspect.Free, CropHandle.Right, 500, 150, 1920, 1080);
        Equal(new CropBox(100, 100, 400, 100), freeRight, "free right edge");
        var freeLeft = EditorMath.ConstrainBox(hitBox, CropAspect.Free, CropHandle.Left, 1000, 150, 1920, 1080);
        Equal(hitBox.Right, freeLeft.X + freeLeft.Width, "free left edge keeps the right edge");
        Check(freeLeft.Width >= 16, "free left edge keeps minimum width");
        var freeCorner = EditorMath.ConstrainBox(hitBox, CropAspect.Free, CropHandle.BottomRight, 500, 400, 1920, 1080);
        Equal(new CropBox(100, 100, 400, 300), freeCorner, "free corner resize");

        // ConstrainBox: fixed aspect resize keeps the ratio.
        var vertBox = EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16);
        var smallerVert = new CropBox(736, 140, 450, 800);
        Check(EditorMath.RateMatches(smallerVert, CropAspect.Vertical9x16), "test 9:16 box has the aspect");
        var vertRight = EditorMath.ConstrainBox(smallerVert, CropAspect.Vertical9x16, CropHandle.Right, 1500, 500, 1920, 1080);
        Check(EditorMath.RateMatches(vertRight, CropAspect.Vertical9x16), "9:16 right drag keeps the aspect");
        Check(vertRight.X == smallerVert.X && vertRight.Width > smallerVert.Width, "9:16 right drag grows from the anchor");
        Check(vertRight.Y >= 0 && vertRight.Bottom <= 1080, "9:16 right drag stays inside vertically");
        var vertLeft = EditorMath.ConstrainBox(smallerVert, CropAspect.Vertical9x16, CropHandle.Left, 0, 500, 1920, 1080);
        Check(EditorMath.RateMatches(vertLeft, CropAspect.Vertical9x16), "9:16 left drag keeps the aspect");
        Check(vertLeft.Right == smallerVert.Right, "9:16 left drag keeps the right anchor");
        Check(vertLeft.X >= 0 && vertLeft.Width > smallerVert.Width, "9:16 left drag grows toward the pointer and stays inside");
        var vertCorner = EditorMath.ConstrainBox(smallerVert, CropAspect.Vertical9x16, CropHandle.BottomRight, 1900, 1070, 1920, 1080);
        Check(EditorMath.RateMatches(vertCorner, CropAspect.Vertical9x16), "9:16 corner drag keeps the aspect");
        Check(vertCorner.X == smallerVert.X && vertCorner.Y == smallerVert.Y, "9:16 corner drag keeps the top-left anchor");
        Check(vertCorner.Right <= 1920 && vertCorner.Bottom <= 1080, "9:16 corner drag stays inside");
        Check(vertCorner.Width > smallerVert.Width, "9:16 corner drag grows toward the pointer");
        var shrunk = EditorMath.ConstrainBox(smallerVert, CropAspect.Vertical9x16, CropHandle.BottomRight, smallerVert.X + 1, smallerVert.Y + 1, 1920, 1080);
        Check(shrunk.Width >= 16 && EditorMath.RateMatches(shrunk, CropAspect.Vertical9x16), "fixed aspect shrink stops at minimum and keeps the aspect");
        var fullHeight = EditorMath.ConstrainBox(vertBox, CropAspect.Vertical9x16, CropHandle.Right, 1900, 500, 1920, 1080);
        Check(EditorMath.RateMatches(fullHeight, CropAspect.Vertical9x16) && fullHeight.Bottom <= 1080 && fullHeight.Width <= 610, "full-height 9:16 stays at its size when dragged wider");

        var wideBox = EditorMath.LargestAspectBox(1920, 1080, CropAspect.Widescreen16x9);
        var tall = EditorMath.ConstrainBox(new CropBox(100, 100, 640, 360), CropAspect.Widescreen16x9, CropHandle.Bottom, 400, 900, 1920, 1080);
        Check(EditorMath.RateMatches(tall, CropAspect.Widescreen16x9), "16:9 bottom drag keeps the aspect");
        Check(tall.Y == 100 && tall.Bottom <= 1080 && tall.Width <= 1920, "16:9 bottom drag keeps the top anchor");
        var movedFixed = EditorMath.ConstrainBox(hitBox, CropAspect.Widescreen16x9, CropHandle.Move, 1900, 1070, 1920, 1080);
        Check(movedFixed.Right <= 1920 && movedFixed.Bottom <= 1080 && (movedFixed.X & 1) == 0 && (movedFixed.Y & 1) == 0, "fixed move clamps inside");
        Equal(wideBox.Width, EditorMath.ConstrainBox(wideBox, CropAspect.Widescreen16x9, CropHandle.Move, 1000, 500, 1920, 1080).Width, "fixed move keeps width");

        // Output sizes.
        var verticalCrop = new CropSettings(CropAspect.Vertical9x16, CropFraming.Crop, v916);
        Equal((608, 1080), EditorMath.ComputeCropOutput(1920, 1080, verticalCrop, null), "crop output no cap");
        Equal((608, 1080), EditorMath.ComputeCropOutput(1920, 1080, verticalCrop, 720), "crop output not upscaled or scaled when already under the cap");
        var fullCrop = new CropSettings(CropAspect.Original, CropFraming.Crop, full);
        Equal((1280, 720), EditorMath.ComputeCropOutput(1920, 1080, fullCrop, 720), "crop output capped at 720p");
        Equal((640, 480), EditorMath.ComputeCropOutput(640, 480, CropSettings.Default(640, 480), 1080), "crop output never upscales");
        Equal((1920, 1080), EditorMath.ComputeCropOutput(1920, 1080, fullCrop, null), "crop output source size");

        var verticalBlurSettings = new CropSettings(CropAspect.Vertical9x16, CropFraming.BlurFill, v916);
        Equal((1080, 1920), EditorMath.ComputeCanvasOutput(1920, 1080, verticalBlurSettings, null), "9:16 canvas from 16:9 source");
        Equal((720, 1280), EditorMath.ComputeCanvasOutput(1920, 1080, verticalBlurSettings, 720), "9:16 canvas 720p cap");
        Equal((1080, 1080), EditorMath.ComputeCanvasOutput(1920, 1080, new CropSettings(CropAspect.Square1x1, CropFraming.BlackBars, sq), null), "1:1 canvas");
        Equal((1920, 1080), EditorMath.ComputeCanvasOutput(1920, 1080, new CropSettings(CropAspect.Widescreen16x9, CropFraming.BlurFill, full), null), "16:9 canvas");
        Equal((1280, 720), EditorMath.ComputeCanvasOutput(1920, 1080, new CropSettings(CropAspect.Widescreen16x9, CropFraming.BlurFill, full), 720), "16:9 canvas 720p");
        Equal((640, 360), EditorMath.ComputeCanvasOutput(640, 480, new CropSettings(CropAspect.Widescreen16x9, CropFraming.BlurFill, new CropBox(0, 0, 640, 480)), null), "16:9 canvas on 4:3 source never upscales");
        Equal((1920, 1080), EditorMath.ComputeCanvasOutput(1080, 1920, new CropSettings(CropAspect.Widescreen16x9, CropFraming.BlurFill, new CropBox(0, 0, 1080, 1920)), null), "16:9 canvas from portrait source");

        // Filter strings.
        var cropPlan = EditorMath.BuildVideoFilter(verticalCrop, 1920, 1080, 480);
        Equal("crop=608:1080:656:0,scale=480:852", cropPlan.Vf, "crop vf with short-side cap");
        Equal(null, cropPlan.FilterComplex, "crop plan has no filter_complex");
        Equal((480, 852), (cropPlan.OutputWidth, cropPlan.OutputHeight), "crop plan output dims");
        Check(cropPlan.HasTransform, "crop plan is a transform");
        var plainPlan = EditorMath.BuildVideoFilter(fullCrop, 1920, 1080, null);
        Equal(null, plainPlan.Vf, "full frame has no filter");
        Check(!plainPlan.HasTransform, "full frame is not a transform");
        Equal((1920, 1080), (plainPlan.OutputWidth, plainPlan.OutputHeight), "full frame output dims");
        var cropOnly = EditorMath.BuildVideoFilter(verticalCrop, 1920, 1080, null);
        Equal("crop=608:1080:656:0", cropOnly.Vf, "crop-only vf");
        var scaledFull = EditorMath.BuildVideoFilter(fullCrop, 1920, 1080, 720);
        Equal("scale=1280:720", scaledFull.Vf, "resolution-only vf");

        var blurPlan = EditorMath.BuildVideoFilter(verticalBlurSettings, 1920, 1080, null);
        Equal(null, blurPlan.Vf, "blur fill has no simple vf");
        Equal((1080, 1920), (blurPlan.OutputWidth, blurPlan.OutputHeight), "blur fill output dims");
        Check(blurPlan.HasTransform, "blur fill is a transform");
        Check(blurPlan.FilterComplex is not null, "blur fill has filter_complex");
        var blurGraph = blurPlan.FilterComplex!;
        Check(blurGraph.StartsWith("[0:v]split=2[bgsrc][fgsrc];[bgsrc]scale=1080:1920:force_original_aspect_ratio=increase:force_divisible_by=2,crop=1080:1920,boxblur=32:2[bg];", StringComparison.Ordinal), "blur fill background graph");
        Check(blurGraph.Contains("[fgsrc]scale=1080:1920:force_original_aspect_ratio=decrease:force_divisible_by=2[fg];", StringComparison.Ordinal), "blur fill foreground graph");
        Check(blurGraph.EndsWith("[bg][fg]overlay=(W-w)/2:(H-h)/2,format=yuv420p[outv]", StringComparison.Ordinal), "blur fill overlay and output label");
        var blur720 = EditorMath.BuildVideoFilter(verticalBlurSettings, 1920, 1080, 720);
        Check(blur720.FilterComplex!.Contains("scale=720:1280:force_original_aspect_ratio=increase", StringComparison.Ordinal), "blur fill 720p graph");
        Check(blur720.FilterComplex!.Contains("boxblur=22:2", StringComparison.Ordinal), "blur fill 720p radius");

        var blackPlan = EditorMath.BuildVideoFilter(new CropSettings(CropAspect.Square1x1, CropFraming.BlackBars, sq), 1920, 1080, null);
        Equal("[0:v]scale=1080:1080:force_original_aspect_ratio=decrease:force_divisible_by=2,pad=1080:1080:(ow-iw)/2:(oh-ih)/2:black,format=yuv420p[outv]", blackPlan.FilterComplex, "black bars graph");
        Equal((1080, 1080), (blackPlan.OutputWidth, blackPlan.OutputHeight), "black bars output dims");
        Equal(null, blackPlan.Vf, "black bars has no simple vf");

        // mpv preview strings.
        Equal("608x1080+656+0", EditorMath.BuildMpvVideoCrop(verticalCrop, 1920, 1080), "mpv video-crop string");
        Equal(null, EditorMath.BuildMpvVideoCrop(fullCrop, 1920, 1080), "mpv video-crop cleared for full frame");
        Equal(null, EditorMath.BuildMpvVideoCrop(verticalBlurSettings, 1920, 1080), "mpv video-crop not used for blur fill");
        var previewCanvas = EditorMath.PreviewCanvas(1920, 1080, verticalBlurSettings);
        Equal((720, 1280), previewCanvas, "preview canvas caps the long side at 1280");
        var previewGraph = EditorMath.BuildPreviewGraph(verticalBlurSettings, 1920, 1080);
        Check(previewGraph is not null, "blur preview graph exists");
        Check(!previewGraph!.Contains("[0:v]", StringComparison.Ordinal) && !previewGraph.Contains("[outv]", StringComparison.Ordinal), "preview graph has no stream labels");
        Check(previewGraph.StartsWith("split=2[bgsrc][fgsrc];", StringComparison.Ordinal), "preview graph starts with split");
        Check(previewGraph.Contains("scale=720:1280:force_original_aspect_ratio=increase", StringComparison.Ordinal), "preview graph uses the preview canvas");
        var previewVf = EditorMath.BuildPreviewVf(verticalBlurSettings, 1920, 1080);
        Check(previewVf is not null && previewVf.StartsWith("lavfi=[", StringComparison.Ordinal) && previewVf.EndsWith("]", StringComparison.Ordinal), "preview vf wrapper");
        var blackPreview = EditorMath.BuildPreviewGraph(new CropSettings(CropAspect.Vertical9x16, CropFraming.BlackBars, v916), 1920, 1080);
        Check(blackPreview is not null && blackPreview.StartsWith("scale=720:1280:force_original_aspect_ratio=decrease", StringComparison.Ordinal) && blackPreview.Contains("pad=720:1280:(ow-iw)/2:(oh-ih)/2:black,format=yuv420p", StringComparison.Ordinal), "black preview graph");
        Equal(null, EditorMath.BuildPreviewGraph(verticalCrop, 1920, 1080), "crop has no preview graph");
        Equal(null, EditorMath.BuildPreviewVf(verticalCrop, 1920, 1080), "crop has no preview vf");
    }

    private static void PureEditorDocumentChecks()
    {
        // Main track layout: the header rows and the drawn lanes share these values, so they line up and scroll together.
        for (var n = 0; n <= 6; n++)
        {
            Equal(EditorTimeline.RulerHeight + n * (EditorTimeline.LayerTrackHeight + EditorTimeline.LayerTrackGap) + EditorTimeline.MainTrackHeight + EditorTimeline.BottomPad,
                EditorTimeline.TimelineHeightFor(n), $"timeline height for {n} layers");
            Equal(EditorTimeline.RulerHeight + n * (EditorTimeline.LayerTrackHeight + EditorTimeline.LayerTrackGap),
                EditorTimeline.MainTrackTopFor(n), $"main track top for {n} layers");
        }

        Equal(EditorTimeline.RulerHeight, EditorTimeline.LayerRowTopFor(3, 4), "top layer header row starts below the ruler");
        Equal(EditorTimeline.RulerHeight + 3 * (EditorTimeline.LayerTrackHeight + EditorTimeline.LayerTrackGap), EditorTimeline.LayerRowTopFor(0, 4), "bottom layer row sits above the main track");
        Equal(EditorTimeline.LayerRowTopFor(3, 4) + EditorTimeline.LayerTrackHeight + EditorTimeline.LayerTrackGap,
            EditorTimeline.LayerRowTopFor(2, 4), "layer rows stack by track height plus gap");
        Check(!EditorTimeline.PressClearsSelection(8), "a press on the ruler keeps the current selection");
        Check(!EditorTimeline.PressClearsSelection(EditorTimeline.RulerHeight), "a press at the ruler baseline keeps the current selection");
        Check(EditorTimeline.PressClearsSelection(EditorTimeline.RulerHeight + 1), "a press in empty track-lane space clears the selection");
        Check(EditorTimeline.PressClearsSelection(EditorTimeline.MainTrackTopFor(0) + EditorTimeline.MainLaneTopOffset), "a press in the empty main lane clears the selection");
        Check(EditorTimeline.MainLaneTopOffset + EditorTimeline.MainLaneHeight <= EditorTimeline.ClipLaneTopOffset, "main video lane does not overlap the clip lane");
        Check(EditorTimeline.ClipLaneTopOffset + EditorTimeline.ClipLaneHeight <= EditorTimeline.MainTrackHeight, "clip lane fits inside the main track row");
        Equal(EditorTimeline.MainTrackHeight,
            EditorTimeline.MainLaneTopOffset + EditorTimeline.MainLaneHeight +
            (EditorTimeline.ClipLaneTopOffset - EditorTimeline.MainLaneTopOffset - EditorTimeline.MainLaneHeight) +
            EditorTimeline.ClipLaneHeight + (EditorTimeline.MainTrackHeight - EditorTimeline.ClipLaneTopOffset - EditorTimeline.ClipLaneHeight),
            "main track header lanes add up to the main track height");

        var doc = new EditorDocument("C:/videos/beach.mp4", 1920, 1080, 25, 100, hasVideo: true);
        Check(!doc.HasWork, "new document has no work");
        Check(!doc.HasSelection, "new document selects nothing");
        Check(!doc.HasMainEdits, "new document has no main video edits");
        Check(doc.SelectedClip is null, "new document has no clip range");
        Equal(1, doc.MainSegments.Count, "new document shows the full video on the main track");
        Equal((0.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "main video part spans the source");
        Equal(1, doc.MainSegments[0].Number, "main video starts as part 1");
        Check(doc.SelectedMainSegment is null, "main video starts unselected");
        Equal(null, doc.RangeStart, "no range without a selection");
        Equal(0.04, doc.MinClipLength, "minimum clip length at 25 fps");
        Equal(CropSettings.Default(1920, 1080), doc.WorkingCrop, "working crop defaults to original");

        // Set clip start/end and handle nudges do nothing without a selected clip.
        doc.SetIn(10);
        doc.SetOut(20);
        doc.NudgeIn(15);
        doc.NudgeOut(16);
        Equal(null, doc.InPoint, "SetIn does nothing without a selected clip");
        Equal(null, doc.OutPoint, "SetOut does nothing without a selected clip");
        Equal((0.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "marks do not edit the main video");
        Equal(null, doc.ConsumeNotice(), "marks do not post a notice without a clip");
        Check(!doc.HasWork, "marks alone are not work");

        // The main video is selectable and editable like any other object: trim, slide, split, delete, restore.
        var mainId = doc.MainSegments[0].Id;
        Check(doc.SelectMainSegment(mainId), "select the main video");
        Check(doc.HasSelection, "main video counts as a selection");
        Equal((0.0, 100.0), (doc.RangeStart!.Value, doc.RangeEnd!.Value), "main video preview range");
        Equal(null, doc.InPoint, "selecting the main video leaves no In handle");
        Equal(null, doc.OutPoint, "selecting the main video leaves no Out handle");
        Check(doc.SelectedClip is null, "the main video is not a clip range");
        doc.SetIn(30);
        doc.SetOut(40);
        doc.NudgeIn(31);
        doc.NudgeOut(32);
        Equal(null, doc.InPoint, "SetIn does nothing while the main video is selected");
        Equal(null, doc.OutPoint, "SetOut does nothing while the main video is selected");
        Equal((0.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "marks do not change the main video bounds");
        var pristineExport = doc.BuildSelectionExportItem();
        Check(pristineExport is not null, "the selected main video can be exported");
        Equal((1, 0.0, 100.0), (pristineExport!.ClipNumber, pristineExport.StartSeconds, pristineExport.EndSeconds), "selected main video export item");
        Equal(0, doc.BuildAllExportItems().Count, "the untouched main video is not exported by Export all");

        Check(doc.TrimMainSegmentStart(mainId, 10), "trim main video start");
        Equal((10.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "main video start trimmed");
        Equal((10.0, 100.0), (doc.MainSegments[0].SourceStartSeconds, doc.MainSegments[0].SourceEndSeconds), "trimming the start cuts the same source range");
        Equal(10.0, doc.RangeStart, "trimmed main video range follows its start");
        Check(doc.HasMainEdits, "a trimmed main video counts as an edit");
        Check(doc.HasWork, "a trimmed main video is work");
        Check(doc.TrimMainSegmentEnd(mainId, 90), "trim main video end");
        Equal((10.0, 90.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "main video end trimmed");
        Equal((10.0, 90.0), (doc.MainSegments[0].SourceStartSeconds, doc.MainSegments[0].SourceEndSeconds), "trimming the end cuts the same source range");
        Check(doc.TrimMainSegmentStart(mainId, 95), "trim main start clamps");
        Equal(90.0 - doc.MinClipLength, doc.MainSegments[0].StartSeconds, "main start stops one frame before its end");
        Check(doc.TrimMainSegmentEnd(mainId, 1), "trim main end clamps");
        Equal(doc.MainSegments[0].StartSeconds + doc.MinClipLength, doc.MainSegments[0].EndSeconds, "main end stops one frame after its start");
        doc.TrimMainSegmentStart(mainId, 10);
        doc.TrimMainSegmentEnd(mainId, 90);
        Equal((10.0, 90.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "main part set to 10..90");
        Equal((10.0, 90.0), (doc.MainSegments[0].SourceStartSeconds, doc.MainSegments[0].SourceEndSeconds), "main part source range back at 10..90");

        Check(doc.MoveMainSegmentTo(mainId, 50), "slide the main video part");
        Equal((20.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "sliding the main part keeps its length and stops at the video end");
        Equal((10.0, 90.0), (doc.MainSegments[0].SourceStartSeconds, doc.MainSegments[0].SourceEndSeconds), "sliding a main part keeps its source range");
        Check(doc.MoveMainSegmentTo(mainId, -20), "slide the main video part left");
        Equal((0.0, 80.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "sliding the main part clamps to zero");
        Equal((10.0, 90.0), (doc.MainSegments[0].SourceStartSeconds, doc.MainSegments[0].SourceEndSeconds), "sliding left keeps the source range");
        doc.TrimMainSegmentStart(mainId, 10);
        doc.TrimMainSegmentEnd(mainId, 90);
        Equal((10.0, 90.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "main part back at 10..90 before split");
        Equal((20.0, 100.0), (doc.MainSegments[0].SourceStartSeconds, doc.MainSegments[0].SourceEndSeconds), "trims after a move follow the source range");

        var rightMain = doc.SplitSelectedMainAt(50);
        Check(rightMain is not null, "split the main video at the playhead");
        Equal(2, doc.MainSegments.Count, "split makes two main video parts");
        Check(doc.SelectedMainSegmentId == mainId, "split keeps the left main part selected");
        Equal((10.0, 50.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "left main part ends at the split");
        Equal((50.0, 90.0), (rightMain!.StartSeconds, rightMain.EndSeconds), "right main part starts at the split");
        Equal((20.0, 60.0), (doc.MainSegments[0].SourceStartSeconds, doc.MainSegments[0].SourceEndSeconds), "left main part gets the first source half");
        Equal((60.0, 100.0), (rightMain.SourceStartSeconds, rightMain.SourceEndSeconds), "right main part gets the second source half");
        Equal(2, rightMain.Number, "right main part gets the next number");
        Check(doc.MainSegments[0].Id == mainId && doc.MainSegments[1].Id == rightMain.Id, "split inserts the right main part after the left");
        Equal((10.0, 50.0), (doc.RangeStart!.Value, doc.RangeEnd!.Value), "split updates the preview range");
        Equal(null, doc.SplitSelectedMainAt(10.02), "split too close to the main part start is rejected");
        Equal(null, doc.SplitSelectedMainAt(49.97), "split too close to the main part end is rejected");
        Equal(null, doc.SplitSelectedMainAt(50), "split at the main part end is rejected");
        Equal(null, doc.SplitSelectedMainAt(5), "split outside the main part is rejected");
        Equal(2, doc.MainSegments.Count, "rejected splits change nothing");

        var editedMainItems = doc.BuildAllExportItems();
        Equal(2, editedMainItems.Count, "split main parts export as two items");
        Equal((1, 20.0, 60.0), (editedMainItems[0].ClipNumber, editedMainItems[0].StartSeconds, editedMainItems[0].EndSeconds), "first main part export item uses its source range");
        Equal((2, 60.0, 100.0), (editedMainItems[1].ClipNumber, editedMainItems[1].StartSeconds, editedMainItems[1].EndSeconds), "second main part export item uses its source range");

        Check(doc.SelectMainSegment(rightMain.Id), "select the right main part");
        Check(doc.DeleteSelectedMainSegment(), "delete the selected main part");
        Equal(1, doc.MainSegments.Count, "one main part remains");
        Check(doc.SelectedMainSegment is null && !doc.HasSelection, "deleting the selected main part clears the selection");
        Equal(null, doc.RangeStart, "no range after deleting the selected main part");
        Check(!doc.DeleteSelectedMainSegment(), "delete without a selected main part fails");
        Check(doc.SelectMainSegment(mainId) && doc.DeleteSelectedMainSegment(), "delete the last main part");
        Equal(0, doc.MainSegments.Count, "the main track can be emptied");
        Check(doc.HasMainEdits, "an empty main track counts as an edit");
        var restoredMain = doc.RestoreMainVideo();
        Check(restoredMain is not null && restoredMain.StartSeconds == 0 && restoredMain.EndSeconds == 100, "restore puts the full video back on the main track");
        Equal(1, doc.MainSegments.Count, "restore leaves one main part");
        Equal(restoredMain!.Id, doc.SelectedMainSegmentId, "restored main video is selected");
        Check(!doc.HasMainEdits, "restored main video has no edits");
        Check(!doc.HasWork, "restored main video leaves no work");
        Equal((0.0, 100.0), (doc.RangeStart!.Value, doc.RangeEnd!.Value), "restored main video range");

        // Main video playback mapping: split halfway, delete the first half, drag the second half to the start.
        var mainEditDoc = new EditorDocument("C:/videos/main-edit.mp4", 1920, 1080, 25, 100, hasVideo: true);
        mainEditDoc.SelectMainSegment(mainEditDoc.MainSegments[0].Id);
        var secondHalf = mainEditDoc.SplitSelectedMainAt(50)!;
        Equal((0.0, 50.0, 0.0, 50.0), (mainEditDoc.MainSegments[0].StartSeconds, mainEditDoc.MainSegments[0].EndSeconds, mainEditDoc.MainSegments[0].SourceStartSeconds, mainEditDoc.MainSegments[0].SourceEndSeconds), "first half covers source 0..50");
        Equal((50.0, 100.0, 50.0, 100.0), (secondHalf.StartSeconds, secondHalf.EndSeconds, secondHalf.SourceStartSeconds, secondHalf.SourceEndSeconds), "second half covers source 50..100");
        Check(mainEditDoc.DeleteSelectedMainSegment(), "delete the first half after the split");
        Equal(1, mainEditDoc.MainSegments.Count, "only the second half remains");
        var remaining = mainEditDoc.MainSegments[0];
        Check(remaining.Id == secondHalf.Id, "the remaining part is the second half");
        Equal((50.0, 100.0, 50.0, 100.0), (remaining.StartSeconds, remaining.EndSeconds, remaining.SourceStartSeconds, remaining.SourceEndSeconds), "second half keeps its timeline place and source range");
        Equal(null, mainEditDoc.SourceTimeAtTimeline(0.0), "timeline start is empty before the move");
        Check(mainEditDoc.MoveMainSegmentTo(remaining.Id, 0), "drag the second half to the timeline start");
        Equal((0.0, 50.0), (remaining.StartSeconds, remaining.EndSeconds), "second half sits at the timeline start");
        Equal((50.0, 100.0), (remaining.SourceStartSeconds, remaining.SourceEndSeconds), "moving the part keeps its source range");
        Equal(50.0, mainEditDoc.SourceTimeAtTimeline(0.0)!.Value, "timeline 0 plays source 50 seconds");
        Equal(75.0, mainEditDoc.SourceTimeAtTimeline(25.0)!.Value, "timeline middle plays source middle");
        Equal(99.5, mainEditDoc.SourceTimeAtTimeline(49.5)!.Value, "timeline end plays the source tail");
        Equal(null, mainEditDoc.SourceTimeAtTimeline(60.0), "after the moved part is an empty gap");
        Equal(0.0, mainEditDoc.TimelineTimeAtSource(remaining.Id, 50.0)!.Value, "source 50 maps to timeline 0");
        Equal(25.0, mainEditDoc.TimelineTimeAtSource(remaining.Id, 75.0)!.Value, "source 75 maps to timeline 25");
        mainEditDoc.SelectMainSegment(remaining.Id);
        var movedSelection = mainEditDoc.BuildSelectionExportItem();
        Equal((2, 50.0, 100.0), (movedSelection!.ClipNumber, movedSelection.StartSeconds, movedSelection.EndSeconds), "selected moved main part exports its source range");
        Equal(0.0, movedSelection.TimelineStartSeconds!.Value, "selected moved main part export keeps its timeline start for layers");
        var movedAll = mainEditDoc.BuildAllExportItems();
        Equal(1, movedAll.Count, "Export all has the moved main part");
        Equal((1, 50.0, 100.0), (movedAll[0].ClipNumber, movedAll[0].StartSeconds, movedAll[0].EndSeconds), "Export all exports the moved part source range");
        Check(mainEditDoc.TrimMainSegmentStart(remaining.Id, 5), "trim the moved part start");
        Equal((5.0, 50.0, 55.0, 100.0), (remaining.StartSeconds, remaining.EndSeconds, remaining.SourceStartSeconds, remaining.SourceEndSeconds), "trimming after a move cuts the source start");
        Check(mainEditDoc.TrimMainSegmentEnd(remaining.Id, 30), "trim the moved part end");
        Equal((5.0, 30.0, 55.0, 80.0), (remaining.StartSeconds, remaining.EndSeconds, remaining.SourceStartSeconds, remaining.SourceEndSeconds), "trimming the end cuts the source end");
        Check(mainEditDoc.TrimMainSegmentStart(remaining.Id, 0), "trim the start back toward source zero");
        Equal((0.0, 30.0, 50.0, 80.0), (remaining.StartSeconds, remaining.EndSeconds, remaining.SourceStartSeconds, remaining.SourceEndSeconds), "trim start stops at source 0");
        Check(mainEditDoc.TrimMainSegmentEnd(remaining.Id, 80), "trim the end past the source end clamps");
        Equal((0.0, 50.0, 50.0, 100.0), (remaining.StartSeconds, remaining.EndSeconds, remaining.SourceStartSeconds, remaining.SourceEndSeconds), "trim end stops at the source end");
        var splitMoved = mainEditDoc.SplitSelectedMainAt(25)!;
        Equal((0.0, 25.0, 50.0, 75.0), (remaining.StartSeconds, remaining.EndSeconds, remaining.SourceStartSeconds, remaining.SourceEndSeconds), "split of a moved part keeps the left source range");
        Equal((25.0, 50.0, 75.0, 100.0), (splitMoved.StartSeconds, splitMoved.EndSeconds, splitMoved.SourceStartSeconds, splitMoved.SourceEndSeconds), "split of a moved part gives the right source range");

        // Main video gaps: empty timeline space is a real gap, not part of a source range.
        Equal((50.0, 100.0), mainEditDoc.MainGapAtTimeline(60.0), "trailing gap after the last main part runs to the timeline end");
        Equal((50.0, 100.0), mainEditDoc.MainGapAtTimeline(99.5), "timeline end minus a moment is still in the trailing gap");
        Equal(null, mainEditDoc.MainGapAtTimeline(100.0), "the exact timeline end is not a gap");
        Equal(null, mainEditDoc.MainGapAtTimeline(10.0), "inside a main part there is no gap");
        Equal(null, mainEditDoc.MainGapAtTimeline(0.0), "timeline start inside a main part is not a gap");
        var gapDoc = new EditorDocument("C:/videos/gaps.mp4", 1920, 1080, 25, 100, hasVideo: true);
        Check(gapDoc.MainGapAtTimeline(25.0) is null, "a pristine main track has no gaps");
        gapDoc.SelectMainSegment(gapDoc.MainSegments[0].Id);
        var gapRight = gapDoc.SplitSelectedMainAt(50.0)!;
        Check(gapDoc.TrimMainSegmentEnd(gapDoc.MainSegments[0].Id, 30.0), "trim the left main part to make an internal gap");
        Check(gapDoc.TrimMainSegmentEnd(gapRight.Id, 90.0), "trim the right main part to make a trailing gap");
        Equal((30.0, 50.0), gapDoc.MainGapAtTimeline(40.0), "internal gap spans between the two main parts");
        Equal((30.0, 50.0), gapDoc.MainGapAtTimeline(30.0), "the gap starts where the left part ends");
        Equal(null, gapDoc.MainGapAtTimeline(20.0), "inside the left main part there is no gap");
        Equal(null, gapDoc.MainGapAtTimeline(60.0), "inside the right main part there is no gap");
        Equal((90.0, 100.0), gapDoc.MainGapAtTimeline(95.0), "trailing gap after the trimmed right part");
        gapDoc.SelectMainSegment(gapDoc.MainSegments[0].Id);
        Check(gapDoc.DeleteSelectedMainSegment(), "delete the left main part to make a leading gap");
        Equal((0.0, 50.0), gapDoc.MainGapAtTimeline(10.0), "leading gap spans from timeline zero to the first part");
        Check(gapDoc.MainSegments.Count == 1 && gapDoc.MainSegments[0].StartSeconds == 50.0, "remaining part starts after the leading gap");
        gapDoc.SelectMainSegment(gapDoc.MainSegments[0].Id);
        Check(gapDoc.DeleteSelectedMainSegment(), "delete the last main part to empty the track");
        Equal((0.0, 100.0), gapDoc.MainGapAtTimeline(25.0), "an empty main track is one full-length gap");
        Equal((0.0, 100.0), gapDoc.MainGapAtTimeline(0.0), "an empty main track gap starts at zero");

        // Clip creation: the clip tool makes a clip around the playhead; then Set start/end edit that selected clip.
        doc.ClearSelection();
        Check(!doc.HasSelection, "clear selection releases the main video");
        var clip = doc.NewClipAround(40, 5);
        Check(clip is not null, "New clip creates a clip around the playhead");
        Equal(1, clip!.Number, "first clip number");
        Equal(1, clip.Id, "first clip id");
        Equal((35.0, 45.0), (clip.StartSeconds, clip.EndSeconds), "new clip spans the playhead window");
        Equal(clip.Id, doc.SelectedClipId, "new clip is selected");
        Equal(null, doc.SelectedMainSegmentId, "clip selection clears the main video selection");
        Equal((35.0, 45.0), (doc.InPoint!.Value, doc.OutPoint!.Value), "new clip loads In and Out");
        Check(doc.SelectedClip is not null, "selected clip gives a valid range");
        Equal((35.0, 45.0), (doc.RangeStart!.Value, doc.RangeEnd!.Value), "selected clip range");
        Equal(CropSettings.Default(1920, 1080), clip.Crop, "new clip starts with the default crop");

        doc.SetIn(38);
        Equal(38.0, clip.StartSeconds, "SetIn updates the selected clip");
        Equal(38.0, doc.InPoint, "SetIn updates In");
        doc.SetOut(42);
        Equal(42.0, clip.EndSeconds, "SetOut updates the selected clip");
        Equal(42.0, doc.OutPoint, "SetOut updates Out");
        doc.SetIn(90);
        Equal(42.0 - doc.MinClipLength, clip.StartSeconds, "SetIn clamps to Out minus one frame");
        doc.SetOut(1);
        Equal(clip.StartSeconds + doc.MinClipLength, clip.EndSeconds, "SetOut clamps to In plus one frame");
        doc.SetIn(35);
        doc.SetOut(45);
        doc.NudgeIn(36);
        Equal(36.0, clip.StartSeconds, "NudgeIn updates the selected clip");
        doc.NudgeOut(44);
        Equal(44.0, clip.EndSeconds, "NudgeOut updates the selected clip");
        doc.NudgeIn(50);
        Equal(44.0 - doc.MinClipLength, clip.StartSeconds, "NudgeIn clamps below Out");
        doc.NudgeOut(0);
        Equal(clip.StartSeconds + doc.MinClipLength, clip.EndSeconds, "NudgeOut clamps above In");
        Equal((0.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "clip marks never edit the main video");
        doc.NudgeIn(35);
        doc.NudgeOut(45);
        Equal((35.0, 45.0), (doc.InPoint!.Value, doc.OutPoint!.Value), "clip marks restored to its bounds");

        Check(doc.SelectMainSegment(doc.MainSegments[0].Id), "select the main video again");
        Check(doc.SelectedClip is null, "main video selection clears the clip selection");
        Equal(null, doc.InPoint, "selecting the main video clears In");
        Equal(null, doc.OutPoint, "selecting the main video clears Out");
        Check(doc.SelectedClip is null, "main video selection leaves no valid clip range");
        doc.SetIn(5);
        doc.SetOut(6);
        Equal((35.0, 45.0), (clip.StartSeconds, clip.EndSeconds), "clip is unchanged while the main video is selected");
        Equal(null, doc.InPoint, "no In handle appears while the main video is selected");
        Equal(null, doc.OutPoint, "no Out handle appears while the main video is selected");

        // Crop applies to the selected clip only and follows selection.
        var vertical = new CropSettings(CropAspect.Vertical9x16, CropFraming.Crop, EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16));
        doc.SelectClip(clip.Id);
        Equal((35.0, 45.0), (doc.InPoint!.Value, doc.OutPoint!.Value), "SelectClip loads the clip marks");
        doc.SetCrop(vertical);
        Equal(vertical, clip.Crop, "crop change updates the selected clip");
        Equal(vertical, doc.WorkingCrop, "crop change updates the working crop");
        doc.SelectMainSegment(doc.MainSegments[0].Id);
        Equal(CropSettings.Default(1920, 1080), doc.WorkingCrop, "selecting the main video resets the working crop");
        Equal(vertical, clip.Crop, "main video selection keeps the clip crop");
        doc.ClearSelection();
        Equal(CropSettings.Default(1920, 1080), doc.WorkingCrop, "clearing the selection resets the working crop");
        Check(!doc.IsCropPreview, "clearing the selection turns crop preview off");

        // New clip clears every selection and mark but keeps existing clips.
        doc.SelectClip(clip.Id);
        doc.SetCrop(vertical);
        doc.IsCropPreview = true;
        doc.NewClip();
        Check(doc.SelectedClip is null && doc.SelectedMainSegment is null && doc.SelectedLayer is null, "New clip clears every selection");
        Check(doc.InPoint is null && doc.OutPoint is null, "New clip clears marks");
        Equal(CropSettings.Default(1920, 1080), doc.WorkingCrop, "New clip resets crop");
        Check(!doc.IsCropPreview, "New clip turns crop preview off");
        Equal(1, doc.Clips.Count, "New clip keeps existing clips");
        Check(doc.SelectedClip is null, "New clip leaves no clip range");
        Equal(null, doc.RangeStart, "no range with nothing selected");
        Equal(vertical, clip.Crop, "New clip keeps the clip crop");
        doc.SelectClip(clip.Id);
        doc.IsCropPreview = true;
        doc.SelectClip(clip.Id);
        Check(!doc.IsCropPreview, "SelectClip turns crop preview off");

        // Selecting a layer clears clip/main selection and marks; Set start/end stay inert.
        var layer = doc.AddLayer(LayerKind.Text, "", "", 0, false, false, 10);
        Check(layer is not null, "add a text layer");
        Equal(null, doc.SelectedClipId, "adding a layer clears the clip selection");
        Equal(null, doc.SelectedMainSegmentId, "adding a layer clears the main video selection");
        Check(doc.InPoint is null && doc.OutPoint is null, "adding a layer clears marks");
        Check(doc.HasSelection && doc.SelectedLayerId == layer!.Id, "new layer is selected");
        doc.SetIn(12);
        doc.SetOut(13);
        Equal((35.0, 45.0), (clip.StartSeconds, clip.EndSeconds), "marks do nothing while a layer is selected");
        Equal(null, doc.InPoint, "no marks appear for a layer");
        doc.NewClip();
        Equal(null, doc.SelectedLayerId, "New clip clears the layer selection");

        // Delete rules: next, previous, then empty; clip numbers are not reused.
        var deleteDoc = new EditorDocument("C:/videos/delete.mp4", 1280, 720, 30, 100, hasVideo: true);
        Check(!deleteDoc.DeleteSelectedClip(), "delete without a selected clip fails");
        var c1 = deleteDoc.NewClipAround(20, 5)!;
        var c2 = deleteDoc.NewClipAround(40, 5)!;
        var c3 = deleteDoc.NewClipAround(60, 5)!;
        Equal((1, 2, 3), (c1.Number, c2.Number, c3.Number), "clip numbers increase");
        Equal(3, deleteDoc.Clips.Count, "three clips created around the playhead");
        Check(deleteDoc.DeleteSelectedClip(), "delete the last clip");
        Check(deleteDoc.SelectedClip is { } afterDelete && afterDelete.Id == c2.Id, "deleting the last clip selects the previous one");
        Equal((35.0, 45.0), (deleteDoc.InPoint!.Value, deleteDoc.OutPoint!.Value), "previous clip loads its marks");
        Equal(c2.Crop, deleteDoc.WorkingCrop, "previous clip loads its crop");
        Check(!deleteDoc.IsCropPreview, "loading a clip turns crop preview off");
        deleteDoc.SelectClip(c1.Id);
        Equal(1, deleteDoc.SelectedClipId, "SelectClip selects by id");
        Equal((15.0, 25.0), (deleteDoc.InPoint!.Value, deleteDoc.OutPoint!.Value), "SelectClip loads the clip marks");
        Check(deleteDoc.DeleteSelectedClip(), "delete the first clip");
        Check(deleteDoc.SelectedClip is { } afterFirst && afterFirst.Id == c2.Id, "deleting the first clip selects the next one");
        var c4 = deleteDoc.NewClipAround(80, 5)!;
        Equal(4, c4.Number, "clip numbers are not reused after delete");
        Equal(2, deleteDoc.Clips.Count, "two clips remain");
        var clipItems = deleteDoc.BuildAllExportItems();
        Equal(2, clipItems.Count, "Export all returns both clips");
        Equal((1, 35.0, 45.0), (clipItems[0].ClipNumber, clipItems[0].StartSeconds, clipItems[0].EndSeconds), "Export all starts at clip number 1");
        Equal((2, 75.0, 85.0), (clipItems[1].ClipNumber, clipItems[1].StartSeconds, clipItems[1].EndSeconds), "Export all keeps clip order");
        Check(deleteDoc.DeleteSelectedClip(), "delete clip 4");
        Check(deleteDoc.SelectedClip is { } back && back.Id == c2.Id, "deleting clip 4 selects clip 2");
        Check(deleteDoc.DeleteSelectedClip(), "delete the last remaining clip");
        Equal(0, deleteDoc.Clips.Count, "no clips remain");
        Check(deleteDoc.SelectedClip is null && deleteDoc.InPoint is null && deleteDoc.OutPoint is null, "deleting the last clip clears selection and marks");
        Check(!deleteDoc.HasWork, "no work after deleting every clip");

        // Export order: edited main parts first, then clips, numbered in sequence.
        var exportDoc = new EditorDocument("C:/videos/export.mp4", 1920, 1080, 25, 100, hasVideo: true);
        exportDoc.SelectMainSegment(exportDoc.MainSegments[0].Id);
        var exportRight = exportDoc.SplitSelectedMainAt(50)!;
        exportDoc.SelectMainSegment(exportDoc.MainSegments[0].Id);
        exportDoc.SetCrop(vertical);
        var exportRightCrop = new CropSettings(CropAspect.Square1x1, CropFraming.BlurFill, EditorMath.LargestAspectBox(1920, 1080, CropAspect.Square1x1));
        exportDoc.SelectMainSegment(exportRight.Id);
        exportDoc.SetCrop(exportRightCrop);
        var exportClip = exportDoc.NewClipAround(20, 5)!;
        var exportItems = exportDoc.BuildAllExportItems();
        Equal(3, exportItems.Count, "Export all includes edited main parts and clips");
        Equal((1, 0.0, 50.0), (exportItems[0].ClipNumber, exportItems[0].StartSeconds, exportItems[0].EndSeconds), "first main part comes first in Export all");
        Equal((2, 50.0, 100.0), (exportItems[1].ClipNumber, exportItems[1].StartSeconds, exportItems[1].EndSeconds), "second main part comes next");
        Equal(CropSettings.Default(1920, 1080), exportItems[0].Crop, "main video parts export with the default crop");
        Equal(CropSettings.Default(1920, 1080), exportItems[1].Crop, "main video crops do not leak into export");
        Equal((3, 15.0, 25.0), (exportItems[2].ClipNumber, exportItems[2].StartSeconds, exportItems[2].EndSeconds), "clip follows the main parts");
        Equal(exportClip.Crop, exportItems[2].Crop, "clip export keeps its crop");
        exportDoc.RestoreMainVideo();
        var clipOnlyItems = exportDoc.BuildAllExportItems();
        Equal(1, clipOnlyItems.Count, "Export all drops the main video after restore");
        Equal((1, 15.0, 25.0), (clipOnlyItems[0].ClipNumber, clipOnlyItems[0].StartSeconds, clipOnlyItems[0].EndSeconds), "Export all renumbers the remaining clip");

        // HasWork by crop alone.
        var cropDoc = new EditorDocument("crop.mp4", 1920, 1080, 25, 100, hasVideo: true);
        cropDoc.SetCrop(vertical);
        Check(cropDoc.HasWork, "non-default crop is work");
        cropDoc.SetCrop(CropSettings.Default(1920, 1080));
        Check(!cropDoc.HasWork, "default crop is not work");

        // Unknown fps falls back to 25; Clear resets everything including the main video.
        var unknownFps = new EditorDocument("x.mp4", 640, 480, double.NaN, 10, hasVideo: true);
        Equal(25.0, unknownFps.Fps, "unknown fps falls back to 25");
        doc.Clear();
        Equal(0, doc.Clips.Count, "Clear removes clips");
        Equal(1, doc.MainSegments.Count, "Clear restores the full main video");
        Check(doc.MainSegments[0].StartSeconds == 0 && doc.MainSegments[0].EndSeconds == 100, "main video spans the source after Clear");
        Check(!doc.HasSelection, "Clear leaves nothing selected");
        Check(!doc.HasMainEdits, "Clear removes main edits");
        Check(!doc.HasWork, "Clear leaves no work");
    }

    private static void PureEditorHistoryChecks()
    {
        var doc = new EditorDocument("C:/videos/history.mp4", 1920, 1080, 25, 100, hasVideo: true);
        Equal(20, EditorDocument.DefaultHistoryLimit, "default history limit constant");
        Equal(20, doc.HistoryLimit, "new editor keeps 20 changes");
        Check(!doc.CanUndo && !doc.CanRedo, "new editor has no undo or redo");
        Check(!doc.Undo() && !doc.Redo(), "undo and redo do nothing with an empty history");

        var mainId = doc.MainSegments[0].Id;
        doc.SelectMainSegment(mainId);
        Check(!doc.CanUndo, "selection is not an undo step");
        Check(doc.TrimMainSegmentStart(mainId, 10), "history: trim main start");
        Check(doc.TrimMainSegmentEnd(mainId, 90), "history: trim main end");
        var right = doc.SplitSelectedMainAt(50);
        Check(right is not null, "history: split main");
        Equal(3, doc.UndoCount, "each edit saves one step");
        doc.TrimMainSegmentEnd(mainId, 50);
        Equal(3, doc.UndoCount, "a no-op edit saves no step");
        doc.ClearSelection();
        doc.SelectMainSegment(mainId);
        Equal(3, doc.UndoCount, "selection changes save no step");

        Check(doc.Undo(), "undo the split");
        Equal(1, doc.MainSegments.Count, "undo split restores one main part");
        Equal((10.0, 90.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "undo split restores the full part range");
        Check(doc.Undo(), "undo the main end trim");
        Equal((10.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "undo restores the previous end");
        Check(doc.Undo(), "undo the main start trim");
        Equal((0.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "undo restores the original main video");
        Check(!doc.CanUndo && !doc.Undo(), "no more steps to undo");

        Check(doc.Redo(), "redo the main start trim");
        Equal((10.0, 100.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "redo restores the first trim");
        Check(doc.Redo(), "redo the main end trim");
        Equal((10.0, 90.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "redo restores the second trim");
        Check(doc.Redo(), "redo the split");
        Equal(2, doc.MainSegments.Count, "redo restores the split parts");
        Check(!doc.CanRedo && !doc.Redo(), "no more steps to redo");

        Check(doc.Undo(), "step back before a new edit");
        Check(doc.CanRedo, "redo is available after undo");
        Check(doc.TrimMainSegmentEnd(mainId, 80), "history: new edit after undo");
        Check(!doc.CanRedo, "a new edit clears the redo history");
        Check(doc.Undo(), "undo the new edit");
        Equal((10.0, 90.0), (doc.MainSegments[0].StartSeconds, doc.MainSegments[0].EndSeconds), "undo restores the pre-edit range");

        // One continuous drag is one undo step.
        var dragDoc = new EditorDocument("C:/videos/drag.mp4", 1920, 1080, 25, 100, hasVideo: true);
        var dragMain = dragDoc.MainSegments[0].Id;
        dragDoc.BeginHistoryGesture("trim-end");
        dragDoc.TrimMainSegmentEnd(dragMain, 90, coalesce: true);
        dragDoc.BeginHistoryGesture("trim-end");
        dragDoc.TrimMainSegmentEnd(dragMain, 80, coalesce: true);
        dragDoc.BeginHistoryGesture("trim-end");
        dragDoc.TrimMainSegmentEnd(dragMain, 70, coalesce: true);
        dragDoc.EndHistoryGesture();
        Equal(1, dragDoc.UndoCount, "a whole drag is one undo step");
        Check(dragDoc.Undo(), "undo the drag");
        Equal((0.0, 100.0), (dragDoc.MainSegments[0].StartSeconds, dragDoc.MainSegments[0].EndSeconds), "undo a drag restores its start state");
        Check(!dragDoc.CanUndo, "a drag makes only one step");
        Check(dragDoc.Redo(), "redo the drag");
        Equal((0.0, 70.0), (dragDoc.MainSegments[0].StartSeconds, dragDoc.MainSegments[0].EndSeconds), "redo a drag restores its end state");
        dragDoc.BeginHistoryGesture("trim-end");
        dragDoc.TrimMainSegmentEnd(dragMain, 70, coalesce: true);
        dragDoc.EndHistoryGesture();
        Equal(1, dragDoc.UndoCount, "a drag with no change saves no step");
        dragDoc.BeginHistoryGesture("trim-end");
        dragDoc.TrimMainSegmentEnd(dragMain, 80, coalesce: true);
        dragDoc.BeginHistoryGesture("trim-end");
        dragDoc.TrimMainSegmentEnd(dragMain, 70, coalesce: true);
        dragDoc.EndHistoryGesture();
        Equal(1, dragDoc.UndoCount, "a drag that returns to its start saves no dead step");
        Equal((0.0, 70.0), (dragDoc.MainSegments[0].StartSeconds, dragDoc.MainSegments[0].EndSeconds), "a reverted drag keeps the start state");
        dragDoc.BeginHistoryGesture("trim-end");
        dragDoc.TrimMainSegmentEnd(dragMain, 60, coalesce: true);
        dragDoc.EndHistoryGesture();
        Check(dragDoc.Undo(), "undo the drag after a reverted drag");
        Equal((0.0, 70.0), (dragDoc.MainSegments[0].StartSeconds, dragDoc.MainSegments[0].EndSeconds), "undo restores the state before the last drag");
        Check(dragDoc.Undo(), "undo the earlier drag");
        Equal((0.0, 100.0), (dragDoc.MainSegments[0].StartSeconds, dragDoc.MainSegments[0].EndSeconds), "undo restores the original state");

        // The history limit is configurable and drops the oldest changes.
        var clampDoc = new EditorDocument("C:/videos/clamp.mp4", 1920, 1080, 25, 100, hasVideo: true);
        clampDoc.HistoryLimit = 0;
        Equal(1, clampDoc.HistoryLimit, "history limit clamps low");
        clampDoc.HistoryLimit = 9999;
        Equal(200, clampDoc.HistoryLimit, "history limit clamps high");

        var limitDoc = new EditorDocument("C:/videos/limit.mp4", 1920, 1080, 25, 100, hasVideo: true);
        limitDoc.HistoryLimit = 3;
        var limitMain = limitDoc.MainSegments[0].Id;
        foreach (var end in new[] { 90.0, 80.0, 70.0, 60.0, 50.0 })
        {
            limitDoc.TrimMainSegmentEnd(limitMain, end);
        }

        Equal(3, limitDoc.UndoCount, "history keeps only the configured number of changes");
        Check(limitDoc.Undo(), "undo 1 under the limit");
        Equal(60.0, limitDoc.MainSegments[0].EndSeconds, "undo 1 restores 60");
        Check(limitDoc.Undo(), "undo 2 under the limit");
        Equal(70.0, limitDoc.MainSegments[0].EndSeconds, "undo 2 restores 70");
        Check(limitDoc.Undo(), "undo 3 under the limit");
        Equal(80.0, limitDoc.MainSegments[0].EndSeconds, "undo 3 restores 80");
        Check(!limitDoc.Undo(), "changes older than the limit are dropped");
        Equal(80.0, limitDoc.MainSegments[0].EndSeconds, "the state stays at the oldest kept step");
        limitDoc.HistoryLimit = 2;
        Equal(2, limitDoc.RedoCount, "lowering the limit trims the redo history too");

        // Clips, layers, text, pixels, crop, ids and cut all undo and redo.
        var workDoc = new EditorDocument("C:/videos/work.mp4", 1920, 1080, 25, 100, hasVideo: true);
        var clip = workDoc.NewClipAround(20, 5)!;
        var layer = workDoc.AddLayer(LayerKind.Text, "", "", 0, false, false, 10)!;
        workDoc.SetLayerTextContent(layer.Id, "Hello");
        workDoc.SetLayerTextPixels(layer.Id, 80);
        var clipCrop = new CropSettings(CropAspect.Vertical9x16, CropFraming.Crop, EditorMath.LargestAspectBox(1920, 1080, CropAspect.Vertical9x16));
        workDoc.SelectClip(clip.Id);
        workDoc.SetCrop(clipCrop);
        Equal(5, workDoc.UndoCount, "clip, layer and property edits each save a step");

        Check(workDoc.Undo(), "undo the crop change");
        Equal(CropSettings.Default(1920, 1080), workDoc.SelectedClip!.Crop, "undo restores the clip crop");
        Equal(CropSettings.Default(1920, 1080), workDoc.WorkingCrop, "undo restores the working crop");
        Check(workDoc.Undo(), "undo the text size change");
        Equal(EditorDocument.DefaultTextPixelSize(1920, 1080), workDoc.Layers[0].TextPixelSize, "undo restores the previous text pixel size");
        Check(workDoc.Undo(), "undo the text content change");
        Equal("Title", workDoc.Layers[0].Text, "undo restores the previous text");
        Check(workDoc.Undo(), "undo adding the layer");
        Equal(0, workDoc.Layers.Count, "undo removes the new layer");
        Check(workDoc.Undo(), "undo adding the clip");
        Equal(0, workDoc.Clips.Count, "undo removes the new clip");
        Check(!workDoc.CanUndo, "all work edits are undone");

        var freshClip = workDoc.NewClipAround(30, 5)!;
        Equal((1, 1), (freshClip.Id, freshClip.Number), "id counters follow the undone state");
        Check(!workDoc.CanRedo, "a new edit after undo clears redo");
        var freshLayer = workDoc.AddLayer(LayerKind.Text, "", "", 0, false, false, 10)!;
        Check(freshLayer.Id == 1 && freshLayer.Name == "Text 1", "layer counters follow the undone state");

        var cutDoc = new EditorDocument("C:/videos/cut.mp4", 1920, 1080, 25, 100, hasVideo: true);
        var cutLayer = cutDoc.AddLayer(LayerKind.Text, "", "", 0, false, false, 10)!;
        cutDoc.SetLayerTextContent(cutLayer.Id, "Cut me");
        Check(cutDoc.CutSelectedLayer(), "history: cut layer");
        Equal(3, cutDoc.UndoCount, "cut saves one undo step");
        Check(cutDoc.Undo(), "undo the cut");
        Equal(1, cutDoc.Layers.Count, "undo brings the cut layer back");
        Equal("Cut me", cutDoc.Layers[0].Text, "undo keeps the cut layer properties");
        Check(cutDoc.Redo(), "redo the cut");
        Equal(0, cutDoc.Layers.Count, "redo removes the cut layer again");

        cutDoc.RestoreProject(null, null, mainSegments: null);
        Check(!cutDoc.CanUndo && !cutDoc.CanRedo, "RestoreProject clears the history");
        var clearDoc = new EditorDocument("C:/videos/clear.mp4", 1920, 1080, 25, 100, hasVideo: true);
        clearDoc.TrimMainSegmentEnd(clearDoc.MainSegments[0].Id, 80);
        Check(clearDoc.CanUndo, "clear history setup");
        clearDoc.Clear();
        Check(!clearDoc.CanUndo && !clearDoc.CanRedo, "Clear clears the history");
    }

    private static void PureEditorLayerChecks()
    {
        // ---- Clip editing: trim, move, split, copy, paste ----
        var doc = new EditorDocument("C:/videos/beach.mp4", 1920, 1080, 25, 100, hasVideo: true);
        var clip = doc.NewClipAround(15, 5)!;
        Equal(10.0, clip.StartSeconds, "clip base start");
        Equal(20.0, clip.EndSeconds, "clip base end");
        doc.TrimClipStart(clip.Id, 12.5);
        Equal(12.5, clip.StartSeconds, "clip trim start");
        Equal(12.5, doc.InPoint, "selected clip trim start moves In");
        doc.TrimClipEnd(clip.Id, 18.5);
        Equal(18.5, clip.EndSeconds, "clip trim end");
        Equal(18.5, doc.OutPoint, "selected clip trim end moves Out");
        doc.TrimClipStart(clip.Id, 30);
        Equal(18.46, clip.StartSeconds, "clip trim start stops at the minimum clip length");
        doc.TrimClipStart(clip.Id, 12.5);
        doc.TrimClipEnd(clip.Id, 100);
        Equal(100.0, clip.EndSeconds, "clip trim end stops at the video end");
        doc.TrimClipEnd(clip.Id, 1);
        Equal(12.54, clip.EndSeconds, "clip trim end stops at the minimum clip length");
        doc.TrimClipEnd(clip.Id, 20);
        doc.MoveClipTo(clip.Id, 50);
        Equal(50.0, clip.StartSeconds, "clip move start");
        Equal(57.5, clip.EndSeconds, "clip move keeps its length");
        Equal(50.0, doc.InPoint, "selected clip move moves In");
        doc.MoveClipTo(clip.Id, 98);
        Equal(92.5, clip.StartSeconds, "clip move clamps to the video end");
        Equal(100.0, clip.EndSeconds, "clip move stays inside the video");
        doc.MoveClipTo(clip.Id, 10);
        Equal(10.0, clip.StartSeconds, "clip move back");

        var right = doc.SplitSelectedClipAt(14);
        Check(right is not null, "split at a point inside the clip");
        Equal(2, doc.Clips.Count, "split makes two clips");
        Check(doc.SelectedClipId == clip.Id, "split keeps the left part selected");
        Equal(10.0, clip.StartSeconds, "left part keeps the start");
        Equal(14.0, clip.EndSeconds, "left part ends at the split");
        Equal(14.0, right!.StartSeconds, "right part starts at the split");
        Equal(17.5, right.EndSeconds, "right part keeps the end");
        Equal(clip.Number + 1, right.Number, "right part gets the next number");
        Equal(clip.Crop, right.Crop, "right part copies the crop");
        Check(doc.Clips[0].Id == clip.Id && doc.Clips[1].Id == right.Id, "split inserts the right part after the left");
        Equal(10.0, doc.InPoint, "split loads the left part In");
        Equal(14.0, doc.OutPoint, "split loads the left part Out");
        Equal(null, doc.SplitSelectedClipAt(10), "split at the clip start is rejected");
        Equal(null, doc.SplitSelectedClipAt(13.99), "split too close to the start is rejected");
        Equal(null, doc.SplitSelectedClipAt(14.01), "split too close to the end is rejected");
        Equal(null, doc.SplitSelectedClipAt(30), "split outside the clip is rejected");

        var copied = doc.CopySelectedClip();
        Check(copied && doc.Clipboard is not null, "copy stores the selected clip");
        Equal(4.0, doc.Clipboard!.Duration, "clipboard keeps the clip length");
        var pasted = doc.PasteClipAt(40);
        Check(pasted is not null, "paste at the playhead");
        Equal(40.0, pasted!.StartSeconds, "pasted clip starts at the playhead");
        Equal(44.0, pasted.EndSeconds, "pasted clip keeps its length");
        Equal(3, doc.Clips.Count, "paste adds a clip");
        Check(doc.SelectedClipId == pasted.Id, "pasted clip is selected");
        var truncated = doc.PasteClipAt(98);
        Check(truncated is not null, "paste near the end");
        Equal(96.0, truncated!.StartSeconds, "paste clamps so the clip fits");
        Equal(100.0, truncated.EndSeconds, "pasted clip ends at the video end");

        var noClip = new EditorDocument("x.mp4", 640, 480, 25, 30, hasVideo: true);
        Check(!noClip.CopySelectedClip(), "copy without a selected clip fails");
        Equal("Select a clip to copy.", noClip.ConsumeNotice(), "copy notice");
        Equal(null, noClip.PasteClipAt(5), "paste without a copied clip fails");
        Equal("Copy a clip first.", noClip.ConsumeNotice(), "paste notice");
        noClip.NewClipAround(4, 5);
        noClip.CopySelectedClip();
        noClip.Clear();
        Check(noClip.Clipboard is null && noClip.Clips.Count == 0, "Clear drops the clipboard too");

        // ---- Layers: add, select, clamp, trim, properties, remove ----
        var videoLayer = doc.AddLayer(LayerKind.Video, "C:/media/pip.mp4", "pip.mp4", 10, true, true, 20, 1280, 720);
        Check(videoLayer is not null, "add a video layer");
        Equal("Video 1", videoLayer!.Name, "video layer auto name");
        Equal(20.0, videoLayer.StartSeconds, "video layer starts at the playhead");
        Equal(30.0, videoLayer.EndSeconds, "video layer spans the source");
        Equal(0.0, videoLayer.SourceInSeconds, "video layer starts at source 0");
        Equal(videoLayer.Id, doc.SelectedLayerId, "new layer is selected");
        Equal(null, doc.SelectedClipId, "selecting a layer clears the clip selection");
        Check(doc.HasWork, "layers count as work");
        Equal(null, doc.AddLayer(LayerKind.Video, "C:/media/audio.mp3", "audio.mp3", 5, false, true, 5), "video layer needs a video track");
        Equal(null, doc.AddLayer(LayerKind.Audio, "C:/media/silent.mp4", "silent.mp4", 5, true, false, 5), "audio layer needs an audio track");
        Equal(null, doc.AddLayer(LayerKind.Audio, "C:/media/a.mp3", "a.mp3", 0.05, false, true, 5), "source shorter than the minimum layer length is rejected");

        var audioLayer = doc.AddLayer(LayerKind.Audio, "C:/media/tune.mp3", "tune.mp3", 12, false, true, 95);
        Check(audioLayer is not null, "add an audio layer");
        Equal("Audio 1", audioLayer!.Name, "audio layer auto name");
        Equal(95.0, audioLayer.StartSeconds, "audio layer start");
        Equal(100.0, audioLayer.EndSeconds, "audio layer clamps to the video end");
        var textLayer = doc.AddLayer(LayerKind.Text, "", "", 0, false, false, 10);
        Check(textLayer is not null, "add a text layer");
        Equal("Text 1", textLayer!.Name, "text layer auto name");
        Equal(10.0, textLayer.StartSeconds, "text layer start");
        Equal(13.0, textLayer.EndSeconds, "text layer default length is three seconds");
        var tailDoc = new EditorDocument("t.mp4", 640, 480, 25, 100, hasVideo: true);
        var tailText = tailDoc.AddLayer(LayerKind.Text, "", "", 0, false, false, 99.95);
        Check(tailText is not null, "text layer at the very end still fits");
        Equal(99.9, tailText!.StartSeconds, "text layer start clamps near the end");
        Equal(100.0, tailText.EndSeconds, "text layer is trimmed at the video end");

        Check(doc.SelectLayer(videoLayer.Id), "select the video layer");
        Equal(null, doc.SelectedClipId, "SelectLayer clears the clip selection");
        doc.SelectClip(clip.Id);
        Equal(clip.Id, doc.SelectedClipId, "select a clip again");
        Equal(null, doc.SelectedLayerId, "SelectClip clears the layer selection");

        doc.SelectLayer(videoLayer.Id);
        doc.MoveLayerTo(videoLayer.Id, 50);
        Equal(50.0, videoLayer.StartSeconds, "layer move start");
        Equal(60.0, videoLayer.EndSeconds, "layer move keeps its length");
        doc.MoveLayerTo(videoLayer.Id, 98);
        Equal(90.0, videoLayer.StartSeconds, "layer move clamps to the video end");
        Equal(100.0, videoLayer.EndSeconds, "layer move stays inside the video");
        doc.TrimLayerStart(videoLayer.Id, 92);
        Equal(92.0, videoLayer.StartSeconds, "layer trim start");
        Equal(2.0, videoLayer.SourceInSeconds, "layer trim start moves the source in point");
        doc.TrimLayerEnd(videoLayer.Id, 110);
        Equal(100.0, videoLayer.EndSeconds, "layer trim end stops at the source length");
        Equal(100.0, videoLayer.EndSeconds, "video layer cannot pass the end of its source");
        doc.TrimLayerEnd(videoLayer.Id, 95);
        Equal(95.0, videoLayer.EndSeconds, "layer trim end");
        doc.TrimLayerStart(videoLayer.Id, 50);
        Equal(90.0, videoLayer.StartSeconds, "layer trim start cannot show source before 0");
        Equal(0.0, videoLayer.SourceInSeconds, "layer trim start clamps source in to 0");
        Equal(5.0, videoLayer.TimelineDuration, "layer keeps the trimmed span");
        Equal(95.0, videoLayer.EndSeconds, "layer end stays where it was trimmed");

        doc.SelectLayer(textLayer.Id);
        doc.TrimLayerStart(textLayer.Id, 8);
        Equal(8.0, textLayer.StartSeconds, "text layer trim start");
        Equal(0.0, textLayer.SourceInSeconds, "text layer has no source offset");
        doc.TrimLayerEnd(textLayer.Id, 120);
        Equal(100.0, textLayer.EndSeconds, "text layer trim end stops at the video end");
        doc.TrimLayerEnd(textLayer.Id, 8.01);
        Equal(8.1, textLayer.EndSeconds, "text layer trim end stops at the minimum layer length");

        Check(doc.SetLayerVolume(audioLayer.Id, 150), "set layer volume");
        Equal(150.0, audioLayer.Volume, "layer volume value");
        doc.SetLayerVolume(audioLayer.Id, 500);
        Equal(200.0, audioLayer.Volume, "layer volume clamps to 200%");
        Check(!doc.SetLayerVolume(audioLayer.Id, double.NaN), "non-finite layer volume is rejected");
        Check(doc.SetLayerMuted(audioLayer.Id, true) && audioLayer.Muted, "mute a layer");
        Check(doc.SetLayerHidden(videoLayer.Id, true) && videoLayer.Hidden, "hide a video layer");
        Check(doc.SetLayerPip(videoLayer.Id, PipCorner.TopLeft, 25), "set layer PIP position");
        Equal(PipCorner.TopLeft, videoLayer.PipCorner, "PIP corner stored");
        Equal(25, videoLayer.PipWidthPercent, "PIP width stored");
        doc.SetLayerPip(videoLayer.Id, PipCorner.Center, 99);
        Equal(45, videoLayer.PipWidthPercent, "PIP width clamps to 45%");
        Check(!doc.SetLayerPip(textLayer.Id, PipCorner.Center, 30), "PIP only applies to video layers");
        Check(doc.SetLayerText(textLayer.Id, "Hello", TextSizeOption.Large, TextPlacement.Top, LayerTextColors.Signal), "set text layer properties");
        Equal("Hello", textLayer.Text, "text stored");
        Equal(TextSizeOption.Large, textLayer.TextSize, "text size stored");
        Equal(TextPlacement.Top, textLayer.TextPlacement, "text placement stored");
        Equal(LayerTextColors.Signal, textLayer.TextColor, "text color stored");
        doc.SetLayerText(textLayer.Id, "x", TextSizeOption.Small, TextPlacement.Center, "");
        Equal(LayerTextColors.Paper, textLayer.TextColor, "blank color falls back to Paper");

        var exported = doc.ExportLayers();
        Equal(3, exported.Count, "ExportLayers returns every layer");
        videoLayer.Volume = 42;
        videoLayer.StartSeconds = 77;
        Equal(100.0, exported.First(l => l.Id == videoLayer.Id).Volume, "export layers are independent clones");
        Equal(90.0, exported.First(l => l.Id == videoLayer.Id).StartSeconds, "export layer times are frozen");
        Check(ReferenceEquals(exported[0], doc.Layers[0]) == false, "export layers are copies");

        doc.SelectLayer(audioLayer.Id);
        Check(doc.RemoveLayer(audioLayer.Id), "remove the selected layer");
        Equal(2, doc.Layers.Count, "layer removed");
        Equal(null, doc.SelectedLayerId, "removing the selected layer clears the selection");
        Check(!doc.RemoveLayer(9999), "removing an unknown layer fails");
        Check(doc.SelectLayer(textLayer.Id), "select text layer");
        doc.NewClip();
        Equal(null, doc.SelectedLayerId, "NewClip clears the layer selection");

        // Layer rules: which layers are effective and when they overlap a clip.
        var rich = new EditorDocument("z.mp4", 1920, 1080, 30, 60, hasVideo: true);
        var pip = rich.AddLayer(LayerKind.Video, "pip.mp4", "pip.mp4", 30, true, true, 5)!;
        pip.StartSeconds = 5; pip.EndSeconds = 25; pip.PipWidthPercent = 30; pip.SourceWidth = 1280; pip.SourceHeight = 720;
        var tune = rich.AddLayer(LayerKind.Audio, "tune.mp3", "tune.mp3", 30, false, true, 8)!;
        tune.StartSeconds = 8; tune.EndSeconds = 20;
        var title = rich.AddLayer(LayerKind.Text, "", "", 0, false, false, 10)!;
        title.StartSeconds = 10; title.EndSeconds = 14; title.Text = "Hello";
        Check(ClipLayerComposer.IsEffective(pip, true), "visible PIP video layer is effective");
        Check(!ClipLayerComposer.IsEffective(pip, false), "video layer is not effective on an audio-only source");
        pip.Hidden = true;
        Check(ClipLayerComposer.IsEffective(pip, true), "hidden video layer with sound is still effective");
        pip.Muted = true;
        Check(!ClipLayerComposer.IsEffective(pip, true), "hidden and muted video layer is not effective");
        pip.Hidden = false; pip.Muted = false;
        pip.Volume = 0;
        pip.Hidden = true; pip.Muted = false;
        Check(!ClipLayerComposer.IsEffective(pip, true), "hidden video layer with zero volume is not effective");
        pip.Hidden = false; pip.Volume = 100;
        Check(ClipLayerComposer.IsEffective(tune, true), "unmuted audio layer is effective");
        tune.Muted = true;
        Check(!ClipLayerComposer.IsEffective(tune, true), "muted audio layer is not effective");
        tune.Muted = false;
        title.Hidden = true;
        Check(!ClipLayerComposer.IsEffective(title, true), "hidden text layer is not effective");
        title.Hidden = false;
        Check(ClipLayerComposer.IsEffective(title, true), "visible text layer is effective");
        Check(!ClipLayerComposer.IsEffective(title, false), "text layer is not effective on an audio-only source");
        title.Text = "   ";
        Check(!ClipLayerComposer.IsEffective(title, true), "blank text layer is not effective");
        title.Text = "Hello";

        Equal(0, ClipLayerComposer.ActiveLayers(rich.Layers, 0, 5, true).Count, "layers need real overlap (touching edge is not overlap)");
        Equal(1, ClipLayerComposer.ActiveLayers(rich.Layers, 0, 5.1, true).Count, "partial overlap counts");
        Equal(3, ClipLayerComposer.ActiveLayers(rich.Layers, 12, 16, true).Count, "all three layers overlap the clip");
        Equal(1, ClipLayerComposer.ActiveLayers(rich.Layers, 12, 16, false).Count, "audio-only source uses only the audio layer");
        Check(ClipLayerComposer.ClipHasLayers(rich.Layers, 12, 16, true), "ClipHasLayers reports overlap");
        Check(!ClipLayerComposer.ClipHasLayers(rich.Layers, 30, 40, true), "ClipHasLayers is false without overlap");
        var at12 = ClipLayerComposer.TextLayersAt(rich.Layers, 12);
        Equal(1, at12.Count, "text layer visible at time inside its bar");
        Equal(0, ClipLayerComposer.TextLayersAt(rich.Layers, 9).Count, "text layer hidden before its start");
        Equal(0, ClipLayerComposer.TextLayersAt(rich.Layers, 15).Count, "text layer hidden after its end");

        // Shared PIP and text metrics used by preview and export.
        var pipRect = VideoConverter.PipRect(1280, 720, 640, 480, PipCorner.BottomRight, 30);
        Equal((858, 394, 384, 288), pipRect, "PIP bottom right rectangle");
        Equal((38, 38, 384, 288), VideoConverter.PipRect(1280, 720, 640, 480, PipCorner.TopLeft, 30), "PIP top left rectangle");
        Equal((448, 216, 384, 288), VideoConverter.PipRect(1280, 720, 640, 480, PipCorner.Center, 30), "PIP centered rectangle");
        var wide = VideoConverter.PipRect(1280, 720, 1280, 720, PipCorner.BottomRight, 20);
        Check(wide.Width == 256 && wide.Height == 144 && wide.X == 986 && wide.Y == 538, "PIP keeps the layer aspect and even size");
        Equal(36, VideoConverter.TextFontPixels(TextSizeOption.Small, 720), "small text height");
        Equal(54, VideoConverter.TextFontPixels(TextSizeOption.Medium, 720), "medium text height");
        Equal(79, VideoConverter.TextFontPixels(TextSizeOption.Large, 720), "large text height");
        Equal(12, VideoConverter.TextFontPixels(TextSizeOption.Small, 100), "text has a minimum readable size");
        Equal("F4F1EA", LayerTextColors.Hex("Paper"), "paper text color hex");
        Equal("BA98FF", LayerTextColors.Hex("Signal"), "signal text color hex");
        Equal("101216", LayerTextColors.Hex("Ink"), "ink text color hex");
        Equal("F4F1EA", LayerTextColors.Hex(null), "unknown color falls back to paper");
    }

    private static Task EditorExtensionChecks()
    {
        // Settings: accent color, new clip window, editor panel sizes.
        var settings = new AppSettings();
        settings.Normalize();
        Equal(ThemeAccent.DefaultHex, settings.AccentColor, "accent color default");
        Equal(5, settings.EditorNewClipSeconds, "new clip window default");
        Equal(300.0, settings.EditorSidebarWidth, "editor sidebar width default");
        Equal(198.0, settings.EditorTimelineHeight, "editor timeline height default");
        settings.AccentColor = "nonsense";
        settings.EditorNewClipSeconds = 999;
        settings.EditorSidebarWidth = 10;
        settings.EditorTimelineHeight = 9000;
        settings.Normalize();
        Equal(ThemeAccent.DefaultHex, settings.AccentColor, "bad accent falls back to the default purple");
        Equal(120, settings.EditorNewClipSeconds, "new clip window clamps high");
        Equal(240.0, settings.EditorSidebarWidth, "editor sidebar width clamps low");
        Equal(460.0, settings.EditorTimelineHeight, "editor timeline height clamps high");
        settings.AccentColor = "#12ab34";
        settings.Normalize();
        Equal("#12AB34", settings.AccentColor, "accent color normalizes to #RRGGBB");
        Equal("#12AB34", ThemeAccent.ToHex(ThemeAccent.Parse("12ab34")), "accent parser accepts bare hex");
        Equal(ThemeAccent.Default, ThemeAccent.Parse("bad"), "accent parser falls back");
        var light = ThemeAccent.Lighten(ThemeAccent.Default, 0.25);
        Check(light.R >= ThemeAccent.Default.R && light.G >= ThemeAccent.Default.G && light.B >= ThemeAccent.Default.B
            && (light.R > ThemeAccent.Default.R || light.G > ThemeAccent.Default.G || light.B > ThemeAccent.Default.B), "lighten brightens channels without darkening any (a maxed channel stays at max)");
        Check(ThemeAccent.Darken(ThemeAccent.Default, 0.25).R < ThemeAccent.Default.R, "darken dims every channel");

        // New clip: a clip centered on the playhead, window on each side.
        var clipDoc = new EditorDocument("C:/videos/beach.mp4", 1920, 1080, 25, 100, hasVideo: true);
        var around = clipDoc.NewClipAround(40, 5);
        Check(around is not null, "NewClipAround creates a clip");
        Equal(35.0, around!.StartSeconds, "NewClipAround starts 5 s before the playhead");
        Equal(45.0, around.EndSeconds, "NewClipAround ends 5 s after the playhead");
        Equal(1, clipDoc.Clips.Count, "NewClipAround adds one clip");
        Equal(around.Id, clipDoc.SelectedClipId, "NewClipAround selects the clip");
        Equal((35.0, 45.0), (clipDoc.InPoint, clipDoc.OutPoint), "NewClipAround keeps marks on the new clip");
        var nearStart = clipDoc.NewClipAround(2, 5);
        Equal((0.0, 7.0), (nearStart!.StartSeconds, nearStart.EndSeconds), "NewClipAround clamps to the start of the video");
        var nearEnd = clipDoc.NewClipAround(98, 5);
        Equal((93.0, 100.0), (nearEnd!.StartSeconds, nearEnd.EndSeconds), "NewClipAround clamps to the end of the video");
        Equal(3, clipDoc.Clips.Count, "NewClipAround keeps earlier clips");
        var tinyDoc = new EditorDocument("x.mp4", 640, 480, 25, 0.02, hasVideo: true);
        Equal(null, tinyDoc.NewClipAround(0.01, 5), "NewClipAround needs room for the minimum clip length");

        // Empty layers and attaching media to them.
        var layerDoc = new EditorDocument("v.mp4", 1920, 1080, 30, 60, hasVideo: true);
        var emptyAudio = layerDoc.AddEmptyLayer(LayerKind.Audio, 10);
        Check(emptyAudio is not null && emptyAudio.IsEmptyMedia && emptyAudio.SourcePath.Length == 0, "empty audio layer starts without media");
        Equal((10.0, 15.0), (emptyAudio!.StartSeconds, emptyAudio.EndSeconds), "empty layer gets the default 5 s length");
        Equal(emptyAudio.Id, layerDoc.SelectedLayerId, "new empty layer is selected");
        Check(layerDoc.AddEmptyLayer(LayerKind.Text, 0) is null, "text is not an empty media layer");
        Check(!layerDoc.SetLayerSource(emptyAudio.Id, "a.wav", "a.wav", 3, false, false, 10), "audio layer rejects a file with no sound");
        Check(!layerDoc.SetLayerSource(emptyAudio.Id, "v.mp4", "v.mp4", 30, true, false, 10), "audio layer rejects a video-only file");
        Check(!layerDoc.SetLayerSource(emptyAudio.Id, "a.wav", "a.wav", 0.01, false, true, 10), "too-short media is rejected");
        Check(layerDoc.SetLayerSource(emptyAudio.Id, "tune.mp3", "tune.mp3", 30, false, true, 10), "attach media to an empty layer");
        Check(!emptyAudio.IsEmptyMedia, "layer has media after attach");
        Equal((10.0, 40.0), (emptyAudio.StartSeconds, emptyAudio.EndSeconds), "attached media spans the file from the layer start");
        Equal("tune.mp3", emptyAudio.SourceFileName, "attached file name is stored");
        var emptyVideo = layerDoc.AddEmptyLayer(LayerKind.Video, 50)!;
        Check(layerDoc.SetLayerSource(emptyVideo.Id, "pip.mp4", "pip.mp4", 30, true, true, 50, 1280, 720), "attach video to an empty video layer");
        Equal((50.0, 60.0), (emptyVideo.StartSeconds, emptyVideo.EndSeconds), "attached video is clamped to the end of the video");
        Equal(1280, emptyVideo.SourceWidth, "attached video keeps its width");

        // Layer clipboard: copy, cut, paste at the playhead.
        var copyDoc = new EditorDocument("v.mp4", 1920, 1080, 30, 60, hasVideo: true);
        var sourceText = copyDoc.AddLayer(LayerKind.Text, "", "", 0, false, false, 5)!;
        copyDoc.SetLayerTextContent(sourceText.Id, "Title");
        copyDoc.SetLayerTextPixels(sourceText.Id, 90);
        copyDoc.SetLayerTextPosition(sourceText.Id, 120, 340);
        copyDoc.SelectLayer(sourceText.Id);
        Check(copyDoc.CopySelectedLayer(), "copy selected layer");
        Equal(1, copyDoc.Layers.Count, "copy does not add a layer");
        var pasted = copyDoc.PasteLayerAt(20);
        Check(pasted is not null && pasted.Id != sourceText.Id, "paste creates a layer with a new id");
        Equal("Title", pasted!.Text, "paste keeps the text");
        Equal(90, pasted.TextPixelSize, "paste keeps the pixel size");
        Equal((120.0, 340.0), (pasted.TextX, pasted.TextY), "paste keeps the pixel position");
        Equal(20.0, pasted.StartSeconds, "paste lands at the playhead");
        Check(pasted.Name != sourceText.Name, "paste gets a fresh layer name");
        Equal(pasted.Id, copyDoc.SelectedLayerId, "pasted layer is selected");
        var beforeCut = copyDoc.Layers.Count;
        Check(copyDoc.CutSelectedLayer(), "cut selected layer");
        Equal(beforeCut - 1, copyDoc.Layers.Count, "cut removes the layer");
        Equal(null, copyDoc.SelectedLayerId, "cut clears the selection");
        var afterCut = copyDoc.PasteLayerAt(30);
        Check(afterCut is not null && afterCut.Text == "Title", "cut layer can be pasted later");
        copyDoc.NewClipAround(40, 5);
        Check(copyDoc.CopySelectedClip(), "copy selected clip");
        Check(copyDoc.ClipboardLayer is null && copyDoc.Clipboard is not null, "copying a clip clears the layer clipboard");
        copyDoc.SelectLayer(sourceText.Id);
        Check(copyDoc.CopySelectedLayer(), "copy layer again");
        Check(copyDoc.Clipboard is null && copyDoc.ClipboardLayer is not null, "copying a layer clears the clip clipboard");

        // Pixel-precise text properties.
        var textDoc = new EditorDocument("t.mp4", 1920, 1080, 30, 30, hasVideo: true);
        var text = textDoc.AddLayer(LayerKind.Text, "", "", 0, false, false, 3)!;
        Equal(81, text.TextPixelSize, "new text starts at 7.5% of the frame height in pixels");
        Check(text.TextX >= 0 && text.TextY >= 0, "new text has an explicit pixel position");
        Check(text.TextBold, "new text starts bold");
        Equal("Segoe UI", text.TextFont, "new text default font");
        Equal("000000", LayerTextColors.Hex(text.TextBackgroundColor), "new text default background color");
        Equal(35.0, text.TextBackgroundOpacity, "new text default background opacity");
        Check(textDoc.SetLayerTextPixels(text.Id, 1234), "set text pixel size");
        Equal(1234, text.TextPixelSize, "pixel size stored exactly");
        textDoc.SetLayerTextPixels(text.Id, 99999);
        Equal(2000, text.TextPixelSize, "pixel size clamps high");
        textDoc.SetLayerTextPixels(text.Id, 1);
        Equal(4, text.TextPixelSize, "pixel size clamps low");
        textDoc.SetLayerTextPixels(text.Id, 64);
        Check(textDoc.SetLayerTextFont(text.Id, "Georgia", false), "set font and boldness");
        Equal("Georgia", text.TextFont, "font family stored");
        Check(!text.TextBold, "bold turns off");
        textDoc.SetLayerTextFont(text.Id, "   ", true);
        Equal("Segoe UI", text.TextFont, "blank font falls back to Segoe UI");
        Check(text.TextBold, "bold turns on");
        Check(textDoc.SetLayerTextColor(text.Id, "#12ab34"), "set hex text color");
        Equal("12AB34", LayerTextColors.Hex(text.TextColor), "hex text color stored");
        textDoc.SetLayerTextColor(text.Id, "bogus");
        Equal("F4F1EA", LayerTextColors.Hex(text.TextColor), "bad text color falls back to paper");
        Check(textDoc.SetLayerTextBackground(text.Id, "#112233", 42.5), "set text background");
        Equal("112233", LayerTextColors.Hex(text.TextBackgroundColor), "background color stored");
        Equal(42.5, text.TextBackgroundOpacity, "background opacity stored");
        textDoc.SetLayerTextBackground(text.Id, null, 500);
        Equal("000000", LayerTextColors.Hex(text.TextBackgroundColor), "bad background falls back to black");
        Equal(100.0, text.TextBackgroundOpacity, "background opacity clamps high");
        Check(textDoc.SetLayerTextPosition(text.Id, 321.4, 210.6), "set text pixel position");
        Equal((321.0, 211.0), (text.TextX, text.TextY), "position rounds to whole pixels");
        textDoc.SetLayerTextPosition(text.Id, 5000, -20);
        Equal((1920.0, 0.0), (text.TextX, text.TextY), "position clamps to the frame");
        Check(textDoc.ResetLayerTextPosition(text.Id), "reset text position");
        Check(text.TextX >= 0 && text.TextY > 100 && text.TextX < 1920, "reset returns the text near the bottom center");
        Equal(64, TextFonts.PixelSize(text, 1080), "pixel size helper prefers the explicit pixel size");
        var legacyText = new EditorLayer { Id = 999, Kind = LayerKind.Text, Text = "Old", TextSize = TextSizeOption.Large };
        Equal(79, TextFonts.PixelSize(legacyText, 720), "legacy preset layers still use preset sizes");

        // Audio effects: speed, pitch, filter, clamping and export chains.
        var fxDoc = new EditorDocument("a.mp4", 1280, 720, 30, 60, hasVideo: true);
        var audio = fxDoc.AddLayer(LayerKind.Audio, "tune.mp3", "tune.mp3", 30, false, true, 5)!;
        Equal(1.0, audio.AudioSpeed, "audio speed default");
        Equal(0.0, audio.AudioPitchSemitones, "audio pitch default");
        Equal(LayerAudioFilter.Off, audio.AudioFilter, "audio filter default off");
        Check(fxDoc.SetLayerAudioFx(audio.Id, 1.5, 7, LayerAudioFilter.BassBoost), "set audio effects");
        Equal(1.5, audio.AudioSpeed, "audio speed stored");
        Equal(7.0, audio.AudioPitchSemitones, "audio pitch stored");
        Equal(LayerAudioFilter.BassBoost, audio.AudioFilter, "audio filter stored");
        Equal(25.0, audio.EndSeconds, "faster playback shortens the bar to fit the file");
        Check(LayerAudioFx.HasEffects(audio), "effects are detected");
        fxDoc.SetLayerAudioFx(audio.Id, 99, -99, LayerAudioFilter.Voice);
        Equal(2.0, audio.AudioSpeed, "audio speed clamps high");
        Equal(-12.0, audio.AudioPitchSemitones, "audio pitch clamps low");
        Equal(20.0, audio.EndSeconds, "speed 2x bar covers at most half the source");
        fxDoc.SetLayerAudioFx(audio.Id, 1, 0, LayerAudioFilter.Off);
        Check(!LayerAudioFx.HasEffects(audio), "effects off is detected");
        Equal(1.5, LayerAudioFx.ClampSpeed(1.5), "speed in range is unchanged");
        Equal(0.5, LayerAudioFx.ClampSpeed(0.1), "speed clamps low");
        Equal(2.0, LayerAudioFx.ClampSpeed(9), "speed clamps high");
        Equal(1.0, LayerAudioFx.ClampSpeed(double.NaN), "NaN speed falls back to 1x");
        Equal(12.0, LayerAudioFx.ClampPitch(99), "pitch clamps high");
        Equal(-12.0, LayerAudioFx.ClampPitch(-99), "pitch clamps low");
        Equal(LayerAudioFilter.HighPass, LayerAudioFx.ParseFilter("high pass"), "filter name parses");
        Equal(LayerAudioFilter.LowPass, LayerAudioFx.ParseFilter("lowpass"), "filter token parses");
        Equal(LayerAudioFilter.Voice, LayerAudioFx.ParseFilter("voice clarity"), "filter label parses");
        Equal(LayerAudioFilter.Off, LayerAudioFx.ParseFilter("nonsense"), "unknown filter falls back to off");
        Equal("Bass boost", LayerAudioFx.FilterLabel(LayerAudioFilter.BassBoost), "filter label");
        Equal("", LayerAudioFx.BuildFfmpeg(1, 0, LayerAudioFilter.Off), "default layer audio chain stays empty");
        Equal("atempo=1.25,alimiter=limit=0.95", LayerAudioFx.BuildFfmpeg(1.25, 0, LayerAudioFilter.Off), "speed chain uses atempo");
        Equal("bass=g=6,alimiter=limit=0.95", LayerAudioFx.BuildFfmpeg(1, 0, LayerAudioFilter.BassBoost), "bass preset chain");
        var pitchChain = LayerAudioFx.BuildFfmpeg(1, 12, LayerAudioFilter.Off);
        Check(pitchChain.StartsWith("asetrate=96000,aresample=48000,atempo=0.5", StringComparison.Ordinal) && pitchChain.EndsWith("alimiter=limit=0.95", StringComparison.Ordinal),
            "+12 semitones doubles the sample rate then halves the tempo: " + pitchChain);
        Equal("lavfi=[bass=g=6,alimiter=limit=0.95]", LayerAudioFx.BuildMpvAf(0, LayerAudioFilter.BassBoost), "mpv filter chain");
        Equal("", LayerAudioFx.BuildMpvAf(0, LayerAudioFilter.Off), "mpv chain is empty without pitch or filter");

        // Saved project cache: fingerprint stays constant after move/rename; cleanup keeps, relocates or deletes.
        using var temp = new TempDir("editor-projects");
        var media = Path.Combine(temp.Path, "clip.mp4");
        var bytes = new byte[700_000];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        File.WriteAllBytes(media, bytes);
        var fingerprint = EditorProjectStore.ComputeFingerprint(media);
        Equal(64, fingerprint.Length, "fingerprint is a SHA-256 hex string");
        var moved = Path.Combine(temp.Path, "renamed.mp4");
        File.Move(media, moved);
        Equal(fingerprint, EditorProjectStore.ComputeFingerprint(moved), "fingerprint is the same after move and rename");
        var other = Path.Combine(temp.Path, "other.mp4");
        var otherBytes = (byte[])bytes.Clone();
        otherBytes[10] ^= 0xFF;
        File.WriteAllBytes(other, otherBytes);
        Check(EditorProjectStore.ComputeFingerprint(other) != fingerprint, "different content gives a different fingerprint");
        Equal("", EditorProjectStore.ComputeFingerprint(Path.Combine(temp.Path, "missing.mp4")), "missing file has no fingerprint");

        var store = Path.Combine(temp.Path, "store");
        var entry = new EditorProjectFile
        {
            Fingerprint = fingerprint,
            SourcePath = moved,
            SourceLength = bytes.Length,
            InPoint = 5,
            OutPoint = 12,
            MainSegments = new List<EditorMainSegment>
            {
                new() { Id = 1, Number = 1, StartSeconds = 0, EndSeconds = 8 },
                new() { Id = 2, Number = 2, StartSeconds = 10, EndSeconds = 20, SourceStartSeconds = 12 }
            },
            Clips = new List<EditorClip> { new() { Id = 1, Number = 1, StartSeconds = 5, EndSeconds = 12 } },
            Layers = new List<EditorLayer>
            {
                new()
                {
                    Id = 1, Kind = LayerKind.Text, Name = "Text 1", Text = "Saved title", StartSeconds = 5, EndSeconds = 12,
                    TextPixelSize = 90, TextX = 100, TextY = 200, TextFont = "Georgia", TextBold = true,
                    TextColor = "12AB34", TextBackgroundColor = "223344", TextBackgroundOpacity = 40
                }
            }
        };
        Check(EditorProjectStore.Save(entry, store), "save a project to the cache");
        Check(File.Exists(EditorProjectStore.CachePathFor(fingerprint, store)), "cache file is named by fingerprint");
        var loaded = EditorProjectStore.Load(fingerprint, store);
        Check(loaded is not null && loaded.Clips.Count == 1 && loaded.Layers.Count == 1, "load the saved project");
        Equal("Saved title", loaded!.Layers[0].Text, "saved text survives the round trip");
        Equal(90, loaded.Layers[0].TextPixelSize, "saved pixel size survives");
        Equal((100.0, 200.0), (loaded.Layers[0].TextX, loaded.Layers[0].TextY), "saved position survives");
        Equal("Georgia", loaded.Layers[0].TextFont, "saved font survives");
        Check(loaded.Layers[0].TextBold, "saved boldness survives");
        Equal("12AB34", loaded.Layers[0].TextColor, "saved text color survives");
        Equal("223344", loaded.Layers[0].TextBackgroundColor, "saved background color survives");
        Equal(40.0, loaded.Layers[0].TextBackgroundOpacity, "saved background opacity survives");
        Equal(12.0, loaded.Clips[0].EndSeconds, "saved clip survives");
        Check(loaded.Version == EditorProjectFile.CurrentVersion && loaded.Version == 3, "saved project is version 3");
        Check(loaded.MainSegments is { Count: 2 }, "saved main video parts survive the round trip");
        Equal(12.0, loaded.MainSegments![1].SourceStartSeconds, "saved main part source start survives");
        Check(EditorProjectStore.HasRestorableProject(new EditorProjectFile { MainSegments = new List<EditorMainSegment> { new() { Id = 1, Number = 1, StartSeconds = 0, EndSeconds = 60, SourceStartSeconds = 30 } } }, 60), "moved main video with no clips is restorable");
        Check(EditorProjectStore.HasRestorableProject(loaded, 60), "project with clips, layers and main parts is restorable");
        Check(EditorProjectStore.HasRestorableProject(new EditorProjectFile { MainSegments = new List<EditorMainSegment> { new() { Id = 1, Number = 1, StartSeconds = 5, EndSeconds = 60 } } }, 60), "main-video-only edit is restorable");
        Check(EditorProjectStore.HasRestorableProject(new EditorProjectFile { MainSegments = new List<EditorMainSegment> { new() { Id = 1, Number = 1, StartSeconds = 0, EndSeconds = 8 }, new() { Id = 2, Number = 2, StartSeconds = 10, EndSeconds = 60 } } }, 60), "split main video with no clips is restorable");
        Check(EditorProjectStore.HasRestorableProject(new EditorProjectFile { MainSegments = new List<EditorMainSegment>() }, 60), "emptied main track is restorable");
        Check(!EditorProjectStore.HasRestorableProject(new EditorProjectFile { MainSegments = new List<EditorMainSegment> { new() { Id = 1, Number = 1, StartSeconds = 0, EndSeconds = 60 } } }, 60), "pristine main video alone is not restorable work");
        Check(!EditorProjectStore.HasRestorableProject(new EditorProjectFile { MainSegments = null }, 60), "legacy project without clips or layers is not restorable work");
        Check(!EditorProjectStore.HasRestorableProject(null, 60), "no saved project is not restorable work");
        Equal((0.0, 8.0), (loaded.MainSegments![0].StartSeconds, loaded.MainSegments[0].EndSeconds), "first saved main part survives");
        Equal((10.0, 20.0), (loaded.MainSegments[1].StartSeconds, loaded.MainSegments[1].EndSeconds), "second saved main part survives");
        Equal((0.0, 8.0, 12.0, 22.0), (loaded.MainSegments[0].SourceStartSeconds, loaded.MainSegments[0].SourceEndSeconds, loaded.MainSegments[1].SourceStartSeconds, loaded.MainSegments[1].SourceEndSeconds), "saved main part source ranges survive");
        var restored = new EditorDocument("restore.mp4", 1920, 1080, 30, 60, hasVideo: true);
        restored.RestoreProject(loaded.Clips, loaded.Layers, loaded.InPoint, loaded.OutPoint, mainSegments: loaded.MainSegments);
        Equal(1, restored.Clips.Count, "restored clip count");
        Equal(1, restored.Layers.Count, "restored layer count");
        Equal("Saved title", restored.Layers[0].Text, "restored layer text");
        Equal(2, restored.MainSegments.Count, "restored main video part count");
        Equal((0.0, 8.0, 10.0, 20.0), (restored.MainSegments[0].StartSeconds, restored.MainSegments[0].EndSeconds, restored.MainSegments[1].StartSeconds, restored.MainSegments[1].EndSeconds), "restored main video edits");
        Equal((12.0, 22.0), (restored.MainSegments[1].SourceStartSeconds, restored.MainSegments[1].SourceEndSeconds), "restored main video keeps its source range");
        Equal(null, restored.SelectedLayerId, "restore starts with no selection");
        Equal(null, restored.SelectedMainSegmentId, "restore leaves the main video unselected");
        Equal(null, restored.SelectedClipId, "restore leaves clips unselected");
        Check(restored.InPoint is null && restored.OutPoint is null, "restore does not load stale clip marks");
        var legacy = new EditorDocument("restore.mp4", 1920, 1080, 30, 60, hasVideo: true);
        legacy.RestoreProject(loaded.Clips, loaded.Layers);
        Equal(1, legacy.MainSegments.Count, "version 1 project restores the full main video");
        Equal((0.0, 60.0), (legacy.MainSegments[0].StartSeconds, legacy.MainSegments[0].EndSeconds), "legacy main video spans the source");
        var legacyStore = Path.Combine(temp.Path, "legacy-store");
        var legacyEntry = new EditorProjectFile
        {
            Version = 2,
            Fingerprint = "legacy-fingerprint",
            SourcePath = moved,
            SourceLength = bytes.Length,
            MainSegments = new List<EditorMainSegment> { new() { Id = 1, Number = 1, StartSeconds = 10, EndSeconds = 30 } }
        };
        Check(EditorProjectStore.Save(legacyEntry, legacyStore), "save a version 2 project");
        var migrated = EditorProjectStore.Load("legacy-fingerprint", legacyStore);
        Check(migrated is not null && migrated.Version == EditorProjectFile.CurrentVersion, "version 2 project upgrades to version 3 on load");
        Equal((10.0, 30.0), (migrated!.MainSegments![0].SourceStartSeconds, migrated.MainSegments[0].SourceEndSeconds), "version 2 main part keeps timeline time as source time");
        var kept = EditorProjectStore.CleanupOnStartup(store, new[] { temp.Path });
        Check(kept.Kept == 1 && kept.Relocated == 0 && kept.Missing == 0 && kept.Removed == 0, "cleanup keeps a project whose video is unchanged");
        using (var locked = new FileStream(moved, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var unreadable = EditorProjectStore.CleanupOnStartup(store, new[] { temp.Path });
            Check(unreadable.Kept == 1 && unreadable.Removed == 0, "cleanup keeps a project while the video is temporarily unreadable");
        }

        var subFolder = Path.Combine(temp.Path, "moved-folder");
        Directory.CreateDirectory(subFolder);
        var movedAgain = Path.Combine(subFolder, "clip-new-name.mp4");
        File.Move(moved, movedAgain);
        var relocated = EditorProjectStore.CleanupOnStartup(store, new[] { temp.Path }, maxCandidatesPerEntry: 50);
        Check(relocated.Relocated == 1 && relocated.Removed == 0, "cleanup relocates a moved and renamed video by fingerprint");
        Equal(movedAgain, EditorProjectStore.Load(fingerprint, store)!.SourcePath, "relocated path is saved in the cache");
        File.Delete(movedAgain);
        var missingResult = EditorProjectStore.CleanupOnStartup(store, new[] { temp.Path }, maxCandidatesPerEntry: 50);
        Check(missingResult.Missing == 1 && missingResult.Removed == 0 && missingResult.Kept == 0, "cleanup keeps a missing video's project under its content id");
        Check(EditorProjectStore.Load(fingerprint, store) is not null, "missing-video project is still available for a moved or copied file");
        File.WriteAllBytes(movedAgain, otherBytes);
        var removedResult = EditorProjectStore.CleanupOnStartup(store, new[] { temp.Path }, maxCandidatesPerEntry: 50);
        Check(removedResult.Removed == 1 && removedResult.Kept == 0 && removedResult.Missing == 0, "cleanup deletes a project when the video content changed");
        Check(EditorProjectStore.Load(fingerprint, store) is null, "deleted project entry is gone");
        return Task.CompletedTask;
    }

    private static void PureSubtitleChecks()
    {
        const string srt = "\uFEFF1\r\n00:00:01,000 --> 00:00:03,500\r\nHello\r\nworld\r\n\r\n2\r\n00:00:04.250 --> 00:00:05.000 X1:10 X2:20\r\nNext line\r\n\r\n3\r\n00:00:06,000 --> 00:00:05,000\r\nBackwards\r\n\r\n4\r\nnot a timing line\r\nText\r\n\r\n5\r\n00:00:07,000 --> 00:00:08,000\r\nLast\r\n";
        var cues = SubtitleCueService.ParseSrt(srt);
        Equal(3, cues.Count, "SRT skips backwards and malformed blocks");
        Equal(1, cues[0].Index, "SRT cue index");
        Equal(1.0, cues[0].StartSeconds, "SRT comma start");
        Equal(3.5, cues[0].EndSeconds, "SRT comma end");
        Equal("Hello\nworld", cues[0].Text, "SRT multiline text");
        Equal(4.25, cues[1].StartSeconds, "SRT dot milliseconds start");
        Equal(5.0, cues[1].EndSeconds, "SRT trailing coordinates ignored");
        Equal("Next line", cues[1].Text, "SRT second cue text");
        Equal(7.0, cues[2].StartSeconds, "SRT last cue");

        const string vtt = "WEBVTT - test\nKind: captions\n\nNOTE a comment\nwith two lines\n\nSTYLE\n::cue { color: white }\n\nREGION\nid:r1\n\nintro\n00:01.000 --> 00:03.500 align:start position:10%\n<v Speaker>Hello</v> &amp; <i>welcome</i>\n\n00:00:04.000 --> 00:00:05.000\nSecond &lt;line&gt; &nbsp;end\n\n00:00:06.000 --> 00:00:07.000\n<c></c>\n\n01:02:03.004 --> 01:02:04.000\nLate cue\n";
        var vttCues = SubtitleCueService.ParseVtt(vtt);
        Equal(3, vttCues.Count, "VTT skips header, notes, styles, regions and empty cues");
        Equal(1.0, vttCues[0].StartSeconds, "VTT start without hours");
        Equal(3.5, vttCues[0].EndSeconds, "VTT end without hours");
        Equal("Hello & welcome", vttCues[0].Text, "VTT tags removed and entities decoded");
        Equal("Second <line>  end", vttCues[1].Text, "VTT entities decode after tag removal");
        Equal(4.0, vttCues[1].StartSeconds, "VTT second cue start");
        Equal(3723.004, vttCues[2].StartSeconds, "VTT hours supported");
        Equal(3724.0, vttCues[2].EndSeconds, "VTT hours end");

        var shifted = SubtitleCueService.Shift(
            new[]
            {
                new SubtitleCue(1, 2.0, 3.0, "drop"),
                new SubtitleCue(2, 9.0, 11.0, "keep"),
                new SubtitleCue(3, 3.0, 4.0, "straddle")
            },
            -3.5);
        Equal(2, shifted.Count, "shift drops cues that end before zero");
        Equal("keep", shifted[0].Text, "shift keeps later cues");
        Equal(5.5, shifted[0].StartSeconds, "shift moves start");
        Equal(7.5, shifted[0].EndSeconds, "shift moves end");
        Equal(1, shifted[0].Index, "shift renumbers from 1");
        Equal("straddle", shifted[1].Text, "shift keeps straddling cue");
        Equal(0.0, shifted[1].StartSeconds, "shift clamps straddling start to 0");
        Equal(0.5, shifted[1].EndSeconds, "shift keeps straddling end");
        Equal(2, shifted[1].Index, "shift renumbers sequential");

        var dropped = SubtitleCueService.Shift(new[] { new SubtitleCue(1, 1.0, 2.0, "x") }, -2.0);
        Equal(0, dropped.Count, "cue ending exactly at zero is dropped");

        var formatted = SubtitleCueService.FormatSrt(shifted);
        Equal("1\n00:00:05,500 --> 00:00:07,500\nkeep\n\n2\n00:00:00,000 --> 00:00:00,500\nstraddle\n\n", formatted, "SRT format exact");
        var bytes = SubtitleCueService.FormatSrtUtf8(shifted);
        Check(bytes.Length > 3 && bytes[0] != 0xEF, "SRT UTF-8 has no BOM");
        Equal("1\n", Encoding.UTF8.GetString(bytes, 0, 2), "SRT UTF-8 starts with the index");

        Check(SubtitleCueService.IsTextSubtitlePath("C:/x/a.SRT"), "srt path");
        Check(SubtitleCueService.IsTextSubtitlePath("a.vtt"), "vtt path");
        Check(!SubtitleCueService.IsTextSubtitlePath("a.ass"), "ass is not a text subtitle here");
        Check(!SubtitleCueService.IsTextSubtitlePath("a.srt.bak"), "extension must be last");
        Check(!SubtitleCueService.IsTextSubtitlePath(null), "null path");
        Check(SubtitleCueService.IsSamePath("C:/Videos/A.srt", "c:\\videos\\a.SRT"), "same path ignores case and slashes");
        Check(!SubtitleCueService.IsSamePath("C:/Videos/A.srt", "C:/Videos/B.srt"), "different paths");
        Check(!SubtitleCueService.IsSamePath(null, "x"), "null path is never the same");
        Equal("My Subs.synced.srt", SubtitleCueService.DefaultExportFileName("C:/x/My Subs.vtt"), "default export file name");
        Equal("subtitles.synced.srt", SubtitleCueService.DefaultExportFileName(""), "default export name for empty path");

        Equal(1.0, SubtitleLaneMath.RoundDelay(0, 80), "lane 80 px is 1 second");
        Equal(0.0, SubtitleLaneMath.RoundDelay(0, 0), "lane zero drag");
        Equal(0.05, SubtitleLaneMath.RoundDelay(0, 4), "lane rounds to 0.05");
        Equal(-0.05, SubtitleLaneMath.RoundDelay(0, -4), "lane negative rounds to 0.05");
        Equal(0.4, SubtitleLaneMath.RoundDelay(0.3, 8), "lane adds to the base delay");
        Equal(600.0, SubtitleLaneMath.RoundDelay(0, 80 * 5000), "lane clamps high");
        Equal(-600.0, SubtitleLaneMath.RoundDelay(0, -80 * 5000), "lane clamps low");
        Equal(0.1, SubtitleLaneMath.NormalizeDelay(0.12), "lane normalize 0.05 rounding");
        Equal(0.15, SubtitleLaneMath.NormalizeDelay(0.13), "lane normalize rounds up");
        Equal(0.0, SubtitleLaneMath.NormalizeDelay(double.NaN), "lane normalize non-finite");

        // Active subtitle path helper.
        var dir = Path.Combine(Path.GetTempPath(), "spektor-pure-subs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var srtPath = Path.Combine(dir, "movie.en.srt");
            var assPath = Path.Combine(dir, "movie.ass");
            File.WriteAllText(srtPath, "1\n00:00:01,000 --> 00:00:02,000\nHi\n");
            File.WriteAllText(assPath, "[Script Info]");
            var external = new TrackInfo { Id = 1, Type = "sub", External = true, FilePath = srtPath, Title = "English" };
            var embedded = new TrackInfo { Id = 2, Type = "sub", External = false, FilePath = "" };
            var ass = new TrackInfo { Id = 3, Type = "sub", External = true, FilePath = assPath };
            var missing = new TrackInfo { Id = 4, Type = "sub", External = true, FilePath = Path.Combine(dir, "gone.srt") };
            var relative = new TrackInfo { Id = 5, Type = "sub", External = true, FilePath = "relative.srt" };
            var tracks = new[] { external, embedded, ass, missing, relative };
            Equal(Path.GetFullPath(srtPath), SubtitleCueService.SelectActiveSubtitlePath(tracks, 1), "selected external srt path");
            Equal(null, SubtitleCueService.SelectActiveSubtitlePath(tracks, 2), "embedded track has no path");
            Equal(null, SubtitleCueService.SelectActiveSubtitlePath(tracks, 3), "ass track has no path");
            Equal(null, SubtitleCueService.SelectActiveSubtitlePath(tracks, 4), "missing file has no path");
            Equal(null, SubtitleCueService.SelectActiveSubtitlePath(tracks, 5), "relative path is rejected");
            Equal(null, SubtitleCueService.SelectActiveSubtitlePath(tracks, null), "no selected track means no path");
            Equal(null, SubtitleCueService.SelectActiveSubtitlePath(tracks, 99), "unknown track id means no path");

            var parsed = SubtitleCueService.ParseFileAsync(srtPath);
            Check(parsed.GetAwaiter().GetResult().Count == 1, "ParseFileAsync reads srt");
            Check(SubtitleCueService.ParseFileAsync(assPath).GetAwaiter().GetResult().Count == 0, "ParseFileAsync ignores other formats");
            Check(SubtitleCueService.ParseFileAsync(Path.Combine(dir, "nope.srt")).GetAwaiter().GetResult().Count == 0, "ParseFileAsync missing file is empty");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void PureM3uChecks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "spektor-pure-m3u-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            var a = Path.Combine(dir, "a.mp4");
            var b = Path.Combine(dir, "b c.mp4");
            var d = Path.Combine(dir, "sub", "d.mp4");
            File.WriteAllText(a, "a");
            File.WriteAllText(b, "b");
            File.WriteAllText(d, "d");

            var formatted = M3uPlaylist.Format(new[]
            {
                (a, "My Song"),
                ("https://example.com/video.mp4", "Remote Video"),
                (b, "Line1\r\nLine2")
            });
            Check(formatted.StartsWith("#EXTM3U\r\n", StringComparison.Ordinal), "M3U starts with EXTM3U");
            Check(formatted.Contains("#EXTINF:-1,My Song\r\n", StringComparison.Ordinal), "M3U EXTINF title");
            Check(formatted.Contains("#EXTINF:-1,Line1 Line2\r\n", StringComparison.Ordinal), "M3U title newlines become spaces");
            Check(formatted.Contains("\r\nhttps://example.com/video.mp4\r\n", StringComparison.Ordinal), "M3U URL line");

            var roundTrip = M3uPlaylist.Parse(formatted, dir);
            Equal(null, roundTrip.Error, "formatted playlist parses");
            Equal(0, roundTrip.SkippedCount, "no skipped entries on round trip");
            Equal(3, roundTrip.Entries.Count, "round trip count");
            Check(roundTrip.Entries[0].IsLocal && string.Equals(roundTrip.Entries[0].Location, a, StringComparison.OrdinalIgnoreCase), "local entry round trip");
            Equal("My Song", roundTrip.Entries[0].Title, "local title round trip");
            Equal(Path.GetDirectoryName(a), roundTrip.Entries[0].HostLabel, "local host label is the folder");
            Check(!roundTrip.Entries[1].IsLocal, "remote entry stays remote");
            Equal("https://example.com/video.mp4", roundTrip.Entries[1].Location, "remote location");
            Equal("example.com", roundTrip.Entries[1].HostLabel, "remote host label");
            Equal("Remote Video", roundTrip.Entries[1].Title, "remote EXTINF title");

            const string mixed = "#EXTM3U\n#EXTINF:-1,Relative\nsub/d.mp4\n# a comment\n#EXTINF:-1,Paren\nb c.mp4\n#EXTINF:-1,Missing\ngone.mp4\n#EXTINF:-1,MissingAbs\nC:\\definitely\\missing\\file.mp4\n#EXTINF:-1,\nhttps://www.example.org/stream\n";
            var parsed = M3uPlaylist.Parse(mixed, dir);
            Equal(3, parsed.Entries.Count, "mixed playlist entries");
            Equal(2, parsed.SkippedCount, "missing entries are counted");
            Equal("Relative", parsed.Entries[0].Title, "relative entry title");
            Equal(Path.GetFullPath(d), parsed.Entries[0].Location, "relative path resolved against playlist folder");
            Equal(Path.GetFullPath(b), parsed.Entries[1].Location, "path with spaces resolved");
            Equal("stream", parsed.Entries[2].Title, "URL title fallback");
            Check(!parsed.Entries[2].IsLocal && parsed.Entries[2].HostLabel == "example.org", "www stripped in host label");

            var filePlaylist = Path.Combine(dir, "list.m3u");
            File.WriteAllText(filePlaylist, "#EXTM3U\r\n#EXTINF:-1,Alpha\r\na.mp4\r\n#EXTINF:-1,Beta\r\nhttps://example.com/b.mp4\r\n", new UTF8Encoding(false));
            var fromFile = M3uPlaylist.ParseFile(filePlaylist);
            Equal(2, fromFile.Entries.Count, "ParseFile reads entries");
            Equal("Alpha", fromFile.Entries[0].Title, "ParseFile resolves relative entries");
            Check(fromFile.Entries[1].Location == "https://example.com/b.mp4", "ParseFile keeps URLs");
            Equal(M3uPlaylist.MissingError, M3uPlaylist.ParseFile(Path.Combine(dir, "none.m3u")).Error, "missing playlist error");

            var empty = M3uPlaylist.Parse("#EXTM3U\n# only comments\n", dir);
            Equal(0, empty.Entries.Count, "empty playlist has no entries");
            Equal(M3uPlaylist.EmptyError, empty.Error, "empty playlist error");
            var missingOnly = M3uPlaylist.Parse("#EXTM3U\ngone.mp4\nalso-gone.mp4\n", dir);
            Equal(2, missingOnly.SkippedCount, "missing-only playlist counts skipped");
            Equal(M3uPlaylist.EmptyError, missingOnly.Error, "missing-only playlist reports the empty error");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void PureAudioChecks()
    {
        Equal("", AudioFilters.BuildChain(AudioEqPreset.Off, false), "flat off chain is empty");
        Equal(
            "lavfi=[equalizer=f=80:t=o:w=2:g=6,equalizer=f=250:t=o:w=2:g=3,alimiter=limit=0.95]",
            AudioFilters.BuildChain(AudioEqPreset.BassBoost, false),
            "bass boost chain");
        Equal(
            "lavfi=[equalizer=f=80:t=o:w=2:g=-4,equalizer=f=250:t=o:w=2:g=-2,equalizer=f=1000:t=o:w=2:g=3,equalizer=f=4000:t=o:w=2:g=4,equalizer=f=12000:t=o:w=2:g=1,alimiter=limit=0.95]",
            AudioFilters.BuildChain(AudioEqPreset.Voice, false),
            "voice chain");
        Equal(
            "lavfi=[equalizer=f=4000:t=o:w=2:g=3,equalizer=f=12000:t=o:w=2:g=6,alimiter=limit=0.95]",
            AudioFilters.BuildChain(AudioEqPreset.TrebleBoost, false),
            "treble boost chain");
        Equal(
            "lavfi=[dynaudnorm=f=200:g=15:p=0.9:m=10,alimiter=limit=0.95]",
            AudioFilters.BuildChain(AudioEqPreset.Off, true),
            "normalize only chain");
        var both = AudioFilters.BuildChain(AudioEqPreset.BassBoost, true);
        Check(both.StartsWith("lavfi=[equalizer=f=80:t=o:w=2:g=6,equalizer=f=250:t=o:w=2:g=3,dynaudnorm=f=200:g=15:p=0.9:m=10,alimiter=limit=0.95]", StringComparison.Ordinal) && both.EndsWith("]", StringComparison.Ordinal), "bass boost plus normalize chain");

        Equal(AudioEqPreset.BassBoost, AudioFilters.ParsePreset("bassboost"), "parse preset bassboost");
        Equal(AudioEqPreset.BassBoost, AudioFilters.ParsePreset("Bass boost"), "parse preset bass boost label");
        Equal(AudioEqPreset.Voice, AudioFilters.ParsePreset(" VOICE "), "parse preset voice");
        Equal(AudioEqPreset.TrebleBoost, AudioFilters.ParsePreset("trebleboost"), "parse preset trebleboost");
        Equal(AudioEqPreset.Off, AudioFilters.ParsePreset("Flat (off)"), "parse preset flat label");
        Equal(AudioEqPreset.Off, AudioFilters.ParsePreset("nonsense"), "parse preset unknown");
        Equal(AudioEqPreset.Off, AudioFilters.ParsePreset(null), "parse preset null");
        Equal("BassBoost", AudioFilters.PresetToSetting(AudioEqPreset.BassBoost), "preset setting value");
        Equal("Off", AudioFilters.PresetToSetting(AudioEqPreset.Off), "off setting value");
        Equal("Flat (off)", AudioFilters.PresetLabel(AudioEqPreset.Off), "flat label");
        Equal("Bass boost", AudioFilters.PresetLabel(AudioEqPreset.BassBoost), "bass label");
        Equal("Voice", AudioFilters.PresetLabel(AudioEqPreset.Voice), "voice label");
        Equal("Treble boost", AudioFilters.PresetLabel(AudioEqPreset.TrebleBoost), "treble label");
        Equal(300, AudioFilters.VolumeMax, "volume max is 300");
    }

    private static async Task PureTitleStateChecks()
    {
        var now = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var clock = () => now = now.AddMinutes(1);
        Equal(TitleStateService.MakeKey("C:/Videos/A.mp4", true), TitleStateService.MakeKey("c:\\videos\\a.mp4", true), "local key is a lowercased full path");
        Equal("https://Example.com/x", TitleStateService.MakeKey("  https://Example.com/x ", false), "link key is trimmed only");

        Equal(null, TitleStateService.ResumableSeconds(null), "resumable null entry");
        Equal(null, TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 4 }), "resume under 5 seconds is ignored");
        Equal(null, TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 5 }), "resume at 5 seconds is ignored");
        Equal(6.0, TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 6 }), "resume without duration");
        Equal(6.0, TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 6, DurationSeconds = 20 }), "resume with duration");
        Equal(null, TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 15, DurationSeconds = 20 }), "resume inside the last 5 seconds is ignored");
        Equal(null, TitleStateService.ResumableSeconds(new TitleStateEntry { ResumeSeconds = 30, DurationSeconds = 20 }), "resume past duration is ignored");

        var store = TitleStateService.CreateInMemory(clock);
        Equal(0, store.GetRecent().Count, "empty store has no recent");
        store.RecordStart("C:/videos/a.mp4", true, "Alpha", "https://img/a.jpg", 120);
        store.RecordStart("https://example.com/watch?v=2", false, "Beta", null, 60);
        var recent = store.GetRecent();
        Equal(2, recent.Count, "two recent entries");
        Equal("Beta", recent[0].Title, "newest recent first");
        Equal("Alpha", recent[1].Title, "older recent second");
        Check(recent[1].IsLocal && recent[0].ThumbnailUrl is null, "record start stores type and thumbnail");
        Equal("https://img/a.jpg", recent[1].ThumbnailUrl, "thumbnail stored");
        Equal(120.0, recent[1].DurationSeconds, "duration stored");

        store.SaveResume("C:/videos/a.mp4", true, 42.3456, 120);
        var found = store.Find("c:/VIDEOS/A.MP4", true);
        Check(found is not null, "Find ignores local path case");
        Equal(42.346, found!.ResumeSeconds, "resume stored rounded to ms");
        Equal(42.346, TitleStateService.ResumableSeconds(found)!.Value, "stored resume is resumable");
        store.SaveResume("C:/videos/a.mp4", true, 117, 120);
        Equal(null, store.Find("C:/videos/a.mp4", true)!.ResumeSeconds, "resume within the last 5 seconds clears");
        store.SaveResume("C:/videos/a.mp4", true, 30, 120);
        Equal(30.0, store.Find("C:/videos/a.mp4", true)!.ResumeSeconds, "resume saved again");
        store.SaveResume("C:/videos/a.mp4", true, double.NaN, 120);
        Equal(30.0, store.Find("C:/videos/a.mp4", true)!.ResumeSeconds, "non-finite position ignored");
        store.ClearResume("C:/videos/a.mp4", true);
        Equal(null, store.Find("C:/videos/a.mp4", true)!.ResumeSeconds, "ClearResume clears");
        Check(store.Find("C:/videos/a.mp4", true) is not null, "entry with recent stays after ClearResume");

        store.SavePrefs("C:/videos/a.mp4", true, 2, "English", "eng", 1, "English", "eng", false, 1.5, 150);
        var prefs = store.Find("C:/videos/a.mp4", true)!;
        Equal(2, prefs.AudioTrackId, "audio track id stored");
        Equal("English", prefs.AudioTrackTitle, "audio track title stored");
        Equal("eng", prefs.AudioTrackLang, "audio track lang stored");
        Equal(1, prefs.SubtitleTrackId, "subtitle track id stored");
        Equal("English", prefs.SubtitleTrackTitle, "subtitle title stored");
        Equal("eng", prefs.SubtitleTrackLang, "subtitle lang stored");
        Equal(false, prefs.SubtitlesOff, "subtitles off stored");
        Equal(1.5, prefs.Speed, "speed stored");
        Equal(150.0, prefs.Volume, "volume stored");
        Check(prefs.Recent, "SavePrefs leaves the recent flag");
        store.SavePrefs("C:/videos/a.mp4", true, 2, "English", "eng", null, null, null, true, 9, 999);
        var prefClamp = store.Find("C:/videos/a.mp4", true)!;
        Equal(true, prefClamp.SubtitlesOff, "subtitles off can be set");
        Equal(4.0, prefClamp.Speed, "speed clamps to 4");
        Equal(300.0, prefClamp.Volume, "volume clamps to 300");
        Equal(null, prefClamp.SubtitleTrackId, "cleared subtitle id");

        // Removing and clearing recent.
        store.SaveResume("https://example.com/watch?v=2", false, 25, 60);
        var betaKey = TitleStateService.MakeKey("https://example.com/watch?v=2", false);
        store.RemoveRecent(betaKey);
        Check(store.Find("https://example.com/watch?v=2", false) is null, "removing a recent entry without prefs drops it");
        var entries = store.GetAll();
        Equal(1, entries.Count, "only the entry with prefs remains");
        store.RecordStart("https://example.com/other", false, "Other", null, 30);
        Equal(2, store.GetRecent().Count, "recent grows again");
        store.ClearRecent();
        Equal(0, store.GetRecent().Count, "ClearRecent empties the recent list");
        Equal(1, store.GetAll().Count, "ClearRecent keeps entries with prefs");
        Check(store.GetAll()[0].Title == "Alpha", "entry with prefs kept");

        // Cap: 40 stored entries.
        var capStore = TitleStateService.CreateInMemory(clock);
        for (var i = 0; i < 45; i++)
        {
            capStore.RecordStart($"C:/videos/v{i:00}.mp4", true, $"Video {i}", null, 60);
        }

        Equal(40, capStore.GetAll().Count, "store caps at 40 entries");
        Check(capStore.Find("C:/videos/v44.mp4", true) is not null, "newest entry survives the cap");
        Check(capStore.Find("C:/videos/v00.mp4", true) is null, "oldest entry is dropped by the cap");
        Equal(12, capStore.GetRecent().Count, "recent page caps at 12");
        Equal("Video 44", capStore.GetRecent()[0].Title, "recent page newest first");

        // Prefs survive the cap longer than plain recent entries.
        var prefsStore = TitleStateService.CreateInMemory(clock);
        for (var i = 0; i < 10; i++)
        {
            prefsStore.RecordStart($"C:/videos/p{i}.mp4", true, $"Prefs {i}", null, 60);
            prefsStore.SavePrefs($"C:/videos/p{i}.mp4", true, null, null, null, null, null, null, false, 1.25 + i * 0.05, 100);
        }

        for (var i = 0; i < 40; i++)
        {
            prefsStore.RecordStart($"C:/videos/plain{i}.mp4", true, $"Plain {i}", null, 60);
        }

        Equal(40, prefsStore.GetAll().Count, "cap enforced with prefs");
        Check(prefsStore.Find("C:/videos/p0.mp4", true) is not null, "entry with prefs survives the cap");

        // File persistence, corrupt backup, and dirty flag.
        var dir = Path.Combine(Path.GetTempPath(), "spektor-pure-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "state.json");
            var fileStore = new TitleStateService(path, clock);
            Check(!fileStore.IsDirty, "fresh store is clean");
            fileStore.RecordStart("C:/videos/a.mp4", true, "Alpha", null, 120);
            fileStore.SaveResume("C:/videos/a.mp4", true, 10, 120);
            fileStore.SavePrefs("C:/videos/a.mp4", true, 1, "English", "eng", null, null, null, false, 2.0, 120);
            Check(fileStore.IsDirty, "mutation marks the store dirty");
            await fileStore.SaveAsync().ConfigureAwait(false);
            Check(!fileStore.IsDirty, "save clears the dirty flag");
            Check(File.Exists(path), "state file written");
            Check(!File.Exists(path + ".tmp"), "temp file removed after save");

            var loaded = new TitleStateService(path, clock);
            await loaded.LoadAsync().ConfigureAwait(false);
            var entry = loaded.Find("C:/videos/a.mp4", true);
            Check(entry is not null, "state reloads from disk");
            Equal("Alpha", entry!.Title, "reloaded title");
            Equal(10.0, entry.ResumeSeconds, "reloaded resume");
            Equal(1, entry.AudioTrackId, "reloaded audio track");
            Equal(2.0, entry.Speed, "reloaded speed");
            Equal(120.0, entry.Volume, "reloaded volume");
            Check(entry.Recent, "reloaded recent flag");

            var corruptPath = Path.Combine(dir, "corrupt.json");
            File.WriteAllText(corruptPath, "{ not json !!");
            var corruptStore = new TitleStateService(corruptPath, clock);
            await corruptStore.LoadAsync().ConfigureAwait(false);
            Equal(0, corruptStore.GetAll().Count, "corrupt state starts empty");
            Check(File.Exists(corruptPath + ".corrupt"), "corrupt state is backed up");

            var memoryStore = TitleStateService.CreateInMemory(clock);
            memoryStore.RecordStart("https://example.com/x", false, "X", null, 10);
            await memoryStore.SaveAsync().ConfigureAwait(false);
            Check(memoryStore.FilePath.Length == 0, "in-memory store has no file path");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task PureExportPresetChecks()
    {
        Equal("Web 720p", ExportPresetsService.NormalizeName("  Web   720p  "), "preset name cleanup");
        Equal(40, ExportPresetsService.NormalizeName(new string('x', 60)).Length, "preset name capped at 40");

        var webm = new ExportOptions(ConversionContainer.WebM, VideoCodecChoice.Vp9, AudioCodecChoice.Opus, 720, 60);
        var optionsJson = ExportPresetsService.Serialize(new[] { new ExportPreset("Web 720p", webm) });
        Check(optionsJson.Contains("\"web 720p\"", StringComparison.OrdinalIgnoreCase) || optionsJson.Contains("\"Web 720p\"", StringComparison.Ordinal), "serialized preset name");
        Check(optionsJson.Contains("\"Vp9\"", StringComparison.Ordinal), "enums serialize as strings");
        var parsedRoundTrip = ExportPresetsService.Parse(optionsJson);
        Equal(1, parsedRoundTrip.Count, "serialized presets parse");
        Equal("Web 720p", parsedRoundTrip[0].Name, "round trip name");
        Equal(webm, parsedRoundTrip[0].Options, "round trip options");

        var forgiving = ExportPresetsService.Parse("""
        {
          "presets": [
            { "name": "Good", "options": { "container": "Mp4", "videoCodec": "H264", "audioCodec": "Aac", "maxHeight": 1080, "compression": 150 } },
            { "name": "BadContainer", "options": { "container": "Avi", "videoCodec": "Auto", "audioCodec": "Auto", "maxHeight": null, "compression": 50 } },
            { "name": "BadCodec", "options": { "container": "WebM", "videoCodec": "H265", "audioCodec": "Auto", "maxHeight": null, "compression": 50 } },
            { "name": "Fixed", "options": { "container": "WebM", "videoCodec": "H265", "audioCodec": "Auto", "maxHeight": 720, "compression": 55 } },
            { "name": "  ", "options": { "container": "Mp4", "videoCodec": "Auto", "audioCodec": "Auto", "maxHeight": null, "compression": 50 } },
            { "name": "good", "options": { "container": "Mkv", "videoCodec": "Auto", "audioCodec": "Auto", "maxHeight": null, "compression": 50 } },
            { "name": "NoOptions" },
            "junk"
          ]
        }
        """);
        Equal(3, forgiving.Count, "parse skips invalid entries and duplicates");
        Equal("Good", forgiving[0].Name, "first valid preset kept");
        Equal(100, forgiving[0].Options.Compression, "compression clamped by Normalize");
        Equal(1080, forgiving[0].Options.MaxHeight, "max height kept");
        Equal("BadCodec", forgiving[1].Name, "entry with codec not allowed in the container is kept and normalized");
        Equal(VideoCodecChoice.Auto, forgiving[1].Options.VideoCodec, "H.265 is not allowed in WebM and normalizes to Auto");
        Equal("Fixed", forgiving[2].Name, "last valid preset kept");
        Equal(VideoCodecChoice.Auto, forgiving[2].Options.VideoCodec, "normalized codec for Fixed");
        Equal(720, forgiving[2].Options.MaxHeight, "Fixed max height");

        var invalidJson = ExportPresetsService.Parse("{ nope");
        Equal(0, invalidJson.Count, "invalid json parses to an empty list");
        Equal(0, ExportPresetsService.Parse("").Count, "empty json parses to an empty list");

        var dir = Path.Combine(Path.GetTempPath(), "spektor-pure-presets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "export-presets.json");
            var service = new ExportPresetsService(path);
            await service.LoadAsync().ConfigureAwait(false);
            Equal(0, service.Presets.Count, "missing preset file loads empty");
            service.AddOrReplace("Web 720p", webm);
            service.AddOrReplace("web 720p", new ExportOptions(ConversionContainer.Mp4, VideoCodecChoice.H264, AudioCodecChoice.Aac, 720, 40));
            Equal(1, service.Presets.Count, "AddOrReplace replaces names without regard to case");
            Equal(ConversionContainer.Mp4, service.Presets[0].Options.Container, "replaced options win");
            service.AddOrReplace("Second", ExportOptions.Default);
            Equal(2, service.Presets.Count, "second preset added");
            await service.SaveAsync().ConfigureAwait(false);
            Check(File.Exists(path), "preset file written");
            Check(!File.Exists(path + ".tmp"), "preset temp file removed");

            var reloaded = new ExportPresetsService(path);
            await reloaded.LoadAsync().ConfigureAwait(false);
            Equal(2, reloaded.Presets.Count, "presets reload");
            Equal("Web 720p", reloaded.Presets[0].Name, "reloaded first preset");
            Equal("Second", reloaded.Presets[1].Name, "reloaded second preset");
            Equal(VideoCodecChoice.H264, reloaded.Presets[0].Options.VideoCodec, "reloaded options");
            Check(reloaded.Delete("second"), "Delete removes a preset by name");
            Check(!reloaded.Delete("second"), "Delete of a missing preset is false");
            Equal(1, reloaded.Presets.Count, "one preset left");

            var corruptPath = Path.Combine(dir, "corrupt-presets.json");
            File.WriteAllText(corruptPath, "{ not json !!");
            var corrupt = new ExportPresetsService(corruptPath);
            await corrupt.LoadAsync().ConfigureAwait(false);
            Equal(0, corrupt.Presets.Count, "corrupt preset file loads empty");
            Check(File.Exists(corruptPath + ".corrupt"), "corrupt preset file is backed up");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void PureHoverPreviewChecks()
    {
        var centered = HoverPreviewPlacement.ComputeBoxOffset(500, 1000, 182, 129);
        Equal(409.0, centered.Left, "hover preview box centered on the pointer");
        Equal(-137.0, centered.Top, "hover preview box sits above the timeline with a gap");
        Equal(0.0, HoverPreviewPlacement.ComputeBoxOffset(20, 1000, 182, 129).Left, "hover preview box clamps at the left end");
        Equal(818.0, HoverPreviewPlacement.ComputeBoxOffset(995, 1000, 182, 129).Left, "hover preview box clamps at the right end");
        Equal(0.0, HoverPreviewPlacement.ComputeBoxOffset(40, 120, 182, 129).Left, "hover preview box clamps on a narrow timeline");

        Equal((745.0, 758.0), HoverPreviewPlacement.ToScreenDip(336, 895, 1.0, 1.0, 409, -137), "hover preview screen position at 100%");
        Equal((745.0, 758.0), HoverPreviewPlacement.ToScreenDip(420, 1118.75, 1.25, 1.25, 409, -137), "hover preview screen position at 125%");
    }

    private static Task PureStoryboardChecks()
    {
        var tiles = StoryboardPlan.Compute(120, 960);
        Equal(10, tiles.Count, "storyboard tile count from width");
        Equal(6.0, tiles[0].TimeSeconds, "storyboard first tile centered");
        Equal(114.0, tiles[9].TimeSeconds, "storyboard last tile centered");
        Equal(0, tiles[0].Index, "storyboard index");
        Equal(6, StoryboardPlan.Compute(120, 100).Count, "storyboard minimum tiles");
        Equal(16, StoryboardPlan.Compute(120, 5000).Count, "storyboard maximum tiles");
        Equal(0, StoryboardPlan.Compute(0, 960).Count, "storyboard needs a duration");
        Equal(0, StoryboardPlan.Compute(double.NaN, 960).Count, "storyboard non-finite duration");
        Equal(6, Math.Clamp((int)Math.Floor(575.0 / 96.0), 6, 16), "storyboard 575 px gives six tiles");

        Equal(1.0, StoryboardPlan.QuantizeTime(1.24, 120), "quantize to 0.5 s bucket");
        Equal(1.5, StoryboardPlan.QuantizeTime(1.74, 120), "quantize next bucket");
        Equal(0.0, StoryboardPlan.QuantizeTime(0.1, 120), "quantize near zero");
        Equal(0.0, StoryboardPlan.QuantizeTime(-3, 120), "quantize negative");
        var last = StoryboardPlan.QuantizeTime(120, 120);
        Check(last >= 0 && last < 120, "quantize stays inside the duration");
        Check(StoryboardPlan.QuantizeTime(3.9, 4) < 4, "quantize clamps near the end");

        using var service = new FramePreviewService();
        Check(!service.CanExtract, "no ffmpeg path means no extraction");
        service.SetMedia("media-1", "C:/videos/a.mp4", PlaybackHeaders.Empty, isRemote: false, 120, available: true);
        var frame = service.GetFrameAsync(10, 168, CancellationToken.None).GetAwaiter().GetResult();
        Check(frame is null, "without ffmpeg the frame request returns null");
        var exact = service.GetFrameExactAsync(10, 160, CancellationToken.None).GetAwaiter().GetResult();
        Check(exact is null, "without ffmpeg the exact request returns null");
        service.Clear();
        service.FfmpegPath = Path.Combine(Path.GetTempPath(), "spektor-missing-ffmpeg.exe");
        Check(!service.CanExtract, "missing ffmpeg path is not usable");
        return Task.CompletedTask;
    }
}
