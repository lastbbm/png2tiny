using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace PNGOptimizer
{
    // Compile with PNGOptimizer.cs, /main:PNGOptimizer.ResizeTests, and the app's references.
    // Usage: ResizeTests.exe <test-output-root> [path-to-oxipng.exe] [ICC-profile-PNG]
    internal static class ResizeTests
    {
        static readonly List<string> Passed = new List<string>();
        static string testRoot;

        static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                Console.Error.WriteLine("Usage: ResizeTests.exe <test-output-root> [path-to-oxipng.exe] [ICC-profile-PNG]");
                return 2;
            }
            try
            {
                testRoot = Path.Combine(Path.GetFullPath(args[0]),
                    "resize-tests-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(testRoot);
                if (args.Length > 1) Engine.Tool = Path.GetFullPath(args[1]);
                Assert(File.Exists(Engine.Tool), "oxipng.exe must exist: " + Engine.Tool);

                TestTargetSizes();
                TestPercentWidthAndPreservation();
                TestNarrowImage();
                TestTransparency();
                TestResizeSurvivesLargerOutput();
                TestCanvasFit();
                TestCanvasIdentity();
                if (args.Length > 2) TestIccMetadata(args[2]);

                string report = "PASS\r\n" + String.Join("\r\n", Passed.ToArray()) + "\r\nFixtures and outputs: " + testRoot + "\r\n";
                File.WriteAllText(Path.Combine(testRoot, "resize-test-result.txt"), report, Encoding.UTF8);
                Console.WriteLine(report);
                return 0;
            }
            catch (Exception error)
            {
                string report = "FAIL\r\n" + String.Join("\r\n", Passed.ToArray()) + "\r\n" + error.ToString();
                if (!String.IsNullOrEmpty(testRoot) && Directory.Exists(testRoot))
                    File.WriteAllText(Path.Combine(testRoot, "resize-test-result.txt"), report, Encoding.UTF8);
                Console.Error.WriteLine(report);
                return 1;
            }
        }

        static void TestTargetSizes()
        {
            Equal(new Size(101, 67), new ResizeOptions().TargetSize(new Size(101, 67)), "Default keeps original dimensions");
            Equal(new Size(51, 34), Options(ResizeMode.Percent, 50m, 1280).TargetSize(new Size(101, 67)), "50% rounds odd dimensions consistently");
            Equal(new Size(30, 18), Options(ResizeMode.Percent, 37.5m, 1280).TargetSize(new Size(80, 48)), "Fractional percentages are supported");
            Equal(new Size(1280, 720), Options(ResizeMode.Width, 100m, 1280).TargetSize(new Size(2560, 1440)), "Width preserves 16:9 ratio");
            Equal(new Size(42, 28), Options(ResizeMode.Width, 100m, 42).TargetSize(new Size(101, 67)), "Width rounds proportional height");
            Equal(new Size(202, 134), Options(ResizeMode.Width, 100m, 202).TargetSize(new Size(101, 67)), "Width can enlarge");
            Equal(new Size(160, 96), Options(ResizeMode.Percent, 200m, 1280).TargetSize(new Size(80, 48)), "Percent can enlarge");
            Equal(new Size(1, 51), Options(ResizeMode.Percent, 50m, 1280).TargetSize(new Size(1, 101)), "Narrow image never rounds width to zero");
            Equal(new Size(1, 1), Options(ResizeMode.Percent, 1m, 1280).TargetSize(new Size(1, 7)), "Tiny targets clamp each dimension to one pixel");
            ThrowsArgument(delegate { Options(ResizeMode.Percent, 0m, 1280).TargetSize(new Size(80, 48)); }, "Zero percentage must be rejected");
            ThrowsArgument(delegate { Options(ResizeMode.Percent, -1m, 1280).TargetSize(new Size(80, 48)); }, "Negative percentage must be rejected");
            ThrowsArgument(delegate { Options(ResizeMode.Width, 100m, 0).TargetSize(new Size(80, 48)); }, "Zero width must be rejected");
            Passed.Add("TargetSize: percentage, decimals, proportional width, enlargement and one-pixel rounding PASS");
            Passed.Add("TargetSize validation: zero/negative percentage and zero width throw ArgumentException PASS");
        }

        static void TestPercentWidthAndPreservation()
        {
            string folder = Path.Combine(testRoot, "中文 空格 & 单引号' 输入");
            Directory.CreateDirectory(folder);
            string source = Path.Combine(folder, "渐变 & 原图'.png");
            using (var bitmap = new Bitmap(101, 67, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                        bitmap.SetPixel(x, y, Color.FromArgb((x * 17 + y * 19) % 256,
                            (x * 29 + y * 11) % 256, (x * 7 + y * 31) % 256, (x * 23 + y * 13) % 256));
                bitmap.SetResolution(144, 144);
                bitmap.Save(source, ImageFormat.Png);
            }
            string sourceHash = Engine.HashFile(source);
            long before = new FileInfo(source).Length;

            Result half = Compress(source, Options(ResizeMode.Percent, 50m, 1280), new Size(51, 34));
            string halfHash = Engine.HashFile(half.Output);
            Result fractional = Compress(source, Options(ResizeMode.Percent, 37.5m, 1280), new Size(38, 25));
            Assert(!String.Equals(half.Output, fractional.Output, StringComparison.OrdinalIgnoreCase), "Repeated output must use a different filename");
            Assert(halfHash == Engine.HashFile(half.Output), "Existing result must not be overwritten");
            Compress(source, Options(ResizeMode.Width, 100m, 40), new Size(40, 27));
            Compress(source, Options(ResizeMode.Width, 100m, 202), new Size(202, 134));

            Result identity = Compress(source, Options(ResizeMode.Percent, 100m, 1280), new Size(101, 67));
            AssertPixelsEqual(source, identity.Output, "100% must retain every decoded RGBA pixel");
            Result legacy = Engine.Compress(source);
            Assert(String.IsNullOrEmpty(legacy.Error), "Legacy compression should succeed");
            AssertPixelsEqual(source, legacy.Output, "Legacy API must keep original pixels and dimensions");

            Assert(sourceHash == Engine.HashFile(source), "Original PNG bytes must be unchanged after all output modes");
            Assert(half.Before == before && fractional.Before == before && identity.Before == before,
                "Before byte counts must refer to the original file");
            Passed.Add("Engine: 50%, 37.5%, proportional width, enlargement, identity and legacy compression PASS");
            Passed.Add("Preservation: source hash, exact RGBA at 100%, Unicode paths and collision numbering PASS");
        }

        static void TestNarrowImage()
        {
            string source = Path.Combine(testRoot, "one-pixel-wide.png");
            using (var bitmap = new Bitmap(1, 7, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < bitmap.Height; y++) bitmap.SetPixel(0, y, Color.FromArgb(128, 220, 80, 30));
                bitmap.Save(source, ImageFormat.Png);
            }
            string sourceHash = Engine.HashFile(source);
            Compress(source, Options(ResizeMode.Percent, 1m, 1280), new Size(1, 1));
            Assert(sourceHash == Engine.HashFile(source), "Narrow original must stay unchanged");
            Passed.Add("Engine: one-pixel-wide input shrinks to a valid 1x1 PNG PASS");
        }

        static void TestTransparency()
        {
            string source = Path.Combine(testRoot, "transparent-and-semitransparent.png");
            Color subject = Color.FromArgb(128, 220, 100, 35);
            using (var bitmap = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                        // Contrasting hidden RGB reveals color bleeding from fully transparent pixels.
                        bitmap.SetPixel(x, y, x >= 16 && x < 48 && y >= 16 && y < 48
                            ? subject : Color.FromArgb(0, 10, 240, 250));
                bitmap.Save(source, ImageFormat.Png);
            }
            string sourceHash = Engine.HashFile(source);
            Result resized = Compress(source, Options(ResizeMode.Width, 100m, 31), new Size(31, 31));
            using (var bitmap = new Bitmap(resized.Output))
            {
                Assert(bitmap.GetPixel(0, 0).A == 0 && bitmap.GetPixel(30, 30).A == 0,
                    "Transparent outer background must remain transparent");
                Color center = bitmap.GetPixel(15, 15);
                Assert(Math.Abs(center.A - 128) <= 1, "Semitransparent subject must retain its opacity");
                bool hasPartialEdge = false;
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        Color pixel = bitmap.GetPixel(x, y);
                        if (pixel.A >= 32 && pixel.A <= 112) hasPartialEdge = true;
                        if (pixel.A < 32) continue;
                        Assert(Math.Abs(pixel.R - subject.R) <= 10 && Math.Abs(pixel.G - subject.G) <= 10 && Math.Abs(pixel.B - subject.B) <= 10,
                            "Resampling must not add black/white or hidden-background color to visible edges at " + x + "," + y);
                    }
                Assert(hasPartialEdge, "Resized subject should have smoothly antialiased partial-alpha edges");
            }
            Assert(sourceHash == Engine.HashFile(source), "Transparent original must stay unchanged");
            Passed.Add("Transparency: transparent corners, retained partial opacity and clean antialiased edges PASS");
        }

        static void TestResizeSurvivesLargerOutput()
        {
            string source = Path.Combine(testRoot, "tiny-original-large-resize.png");
            using (var bitmap = new Bitmap(4, 4, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                        bitmap.SetPixel(x, y, Color.FromArgb(255,
                            (x * 97 + y * 37) % 256, (x * 47 + y * 113) % 256, (x * 71 + y * 19) % 256));
                bitmap.Save(source, ImageFormat.Png);
            }
            string sourceHash = Engine.HashFile(source);
            Result result = Compress(source, Options(ResizeMode.Width, 100m, 384), new Size(384, 384));
            Assert(result.After > result.Before,
                "Regression fixture must produce an output larger than its tiny original, exercising the old fallback condition");
            Assert(sourceHash == Engine.HashFile(source), "Enlarged original must stay unchanged");
            Passed.Add("Fallback regression: a larger resized output retains requested 384x384 dimensions PASS");
        }

        static void TestCanvasFit()
        {
            Color subject = Color.FromArgb(128, 192, 48, 96);
            Color overWhite = Color.FromArgb(255, 223, 151, 175);
            string landscape = Path.Combine(testRoot, "canvas-landscape.png");
            string portrait = Path.Combine(testRoot, "canvas-portrait.png");
            SaveCanvasFixture(landscape, new Size(12, 5), subject, false);
            SaveCanvasFixture(portrait, new Size(24, 72), subject, false);
            string landscapeHash = Engine.HashFile(landscape);
            string portraitHash = Engine.HashFile(portrait);

            // Scale to 21x9, rounding 8.75px in height. The seven padding rows split as 3 above and 4 below.
            Size landscapeCanvas = new Size(21, 16);
            Result transparent = Compress(landscape, CanvasOptions(landscapeCanvas, CanvasBackground.Transparent), landscapeCanvas);
            ExpectCanvasPixels(transparent.Output, new Rectangle(0, 3, 21, 9), subject, Color.Transparent);

            // Downscale the portrait to 7x21. The odd padding splits as 3 left and 4 right.
            Size portraitCanvas = new Size(14, 21);
            Result white = Compress(portrait, CanvasOptions(portraitCanvas, CanvasBackground.White), portraitCanvas);
            ExpectCanvasPixels(white.Output, new Rectangle(3, 0, 7, 21), overWhite, Color.White);

            Assert(landscapeHash == Engine.HashFile(landscape), "Canvas processing must preserve the landscape source");
            Assert(portraitHash == Engine.HashFile(portrait), "Canvas processing must preserve the portrait source");
            Passed.Add("Canvas fit: landscape enlarged and letterboxed, portrait reduced and pillarboxed, odd padding and background colors PASS");
        }

        static void TestCanvasIdentity()
        {
            Color subject = Color.FromArgb(128, 192, 48, 96);
            Size size = new Size(12, 10);
            string source = Path.Combine(testRoot, "canvas-original-size.png");
            SaveCanvasFixture(source, size, subject, true);
            string sourceHash = Engine.HashFile(source);

            var defaultBackground = new ResizeOptions { Mode = ResizeMode.Canvas, CanvasWidth = size.Width, CanvasHeight = size.Height };
            Result transparent = Compress(source, defaultBackground, size);
            AssertPixelsEqual(source, transparent.Output, "Same-size transparent canvas must keep every RGBA pixel");

            Result white = Compress(source, CanvasOptions(size, CanvasBackground.White), size);
            using (var bitmap = new Bitmap(white.Output))
            {
                Color overWhite = Color.FromArgb(255, 223, 151, 175);
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                        ExpectColor(x < 4 && y < 4 ? Color.White : overWhite, bitmap.GetPixel(x, y), x, y);
            }
            Assert(sourceHash == Engine.HashFile(source), "Same-size canvas processing must preserve the source");
            Passed.Add("Canvas at original size: default transparent mode retains RGBA and white mode flattens transparency PASS");
        }

        static ResizeOptions CanvasOptions(Size size, CanvasBackground background)
        {
            return new ResizeOptions
            {
                Mode = ResizeMode.Canvas,
                CanvasWidth = size.Width,
                CanvasHeight = size.Height,
                CanvasBackground = background
            };
        }

        static void SaveCanvasFixture(string path, Size size, Color subject, bool transparentCorner)
        {
            using (var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                        bitmap.SetPixel(x, y, transparentCorner && x < 4 && y < 4 ? Color.Transparent : subject);
                bitmap.Save(path, ImageFormat.Png);
            }
        }

        static void ExpectCanvasPixels(string path, Rectangle content, Color subject, Color background)
        {
            using (var bitmap = new Bitmap(path))
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                        ExpectColor(content.Contains(x, y) ? subject : background, bitmap.GetPixel(x, y), x, y);
        }

        static void ExpectColor(Color expected, Color actual, int x, int y)
        {
            // PNG encoding and GDI+ premultiplication may round visible channels by a few levels.
            bool matches = expected.A == 0 || expected.A == 255
                ? actual.A == expected.A : Math.Abs(actual.A - expected.A) <= 2;
            if (expected.A != 0)
                matches = matches && Math.Abs(actual.R - expected.R) <= 3
                    && Math.Abs(actual.G - expected.G) <= 3 && Math.Abs(actual.B - expected.B) <= 3;
            Assert(matches, "Unexpected canvas color at " + x + "," + y + ": expected " + expected + ", got " + actual);
        }

        static void TestIccMetadata(string fixture)
        {
            fixture = Path.GetFullPath(fixture);
            Assert(File.Exists(fixture), "ICC fixture must exist: " + fixture);
            string externalHash = Engine.HashFile(fixture);
            string folder = Path.Combine(testRoot, "ICC 色彩信息验证");
            Directory.CreateDirectory(folder);
            string source = Path.Combine(folder, "带 ICC 配置的原图.png");
            File.Copy(fixture, source);
            string sourceHash = Engine.HashFile(source);
            Dictionary<string, byte[]> before = ReadDisplayChunks(source);
            Assert(before.ContainsKey("iCCP"), "Optional ICC fixture must contain an iCCP profile");
            Size original;
            using (var bitmap = new Bitmap(source)) original = bitmap.Size;
            int height = Math.Max(1, checked((int)Decimal.Round((decimal)original.Height * 320m / original.Width,
                0, MidpointRounding.AwayFromZero)));
            Result result = Compress(source, Options(ResizeMode.Width, 100m, 320), new Size(320, height));
            Dictionary<string, byte[]> after = ReadDisplayChunks(result.Output);
            Assert(before.Count == after.Count, "Resizing must retain the set of display metadata chunks");
            foreach (KeyValuePair<string, byte[]> chunk in before)
                Assert(after.ContainsKey(chunk.Key) && chunk.Value.SequenceEqual(after[chunk.Key]),
                    "Resizing must retain " + chunk.Key + (chunk.Key == "iCCP" ? " decompressed profile bytes" : " bytes"));
            Assert(sourceHash == Engine.HashFile(source), "Copied ICC source must remain byte-identical");
            Assert(externalHash == Engine.HashFile(fixture), "External ICC fixture must remain byte-identical");
            Passed.Add("ICC fixture: proportional 320px output, unchanged original, decompressed iCCP and gAMA/cHRM/pHYs/cICP/sRGB preservation PASS");
        }

        static Dictionary<string, byte[]> ReadDisplayChunks(string path)
        {
            var chunks = new Dictionary<string, byte[]>();
            var keep = new HashSet<string>(new[] { "iCCP", "gAMA", "cHRM", "pHYs", "cICP", "sRGB" });
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                Assert(reader.ReadBytes(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                    "Metadata fixture must have a PNG signature");
                while (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    byte[] lengthBytes = reader.ReadBytes(4);
                    Assert(lengthBytes.Length == 4, "PNG chunk length must be complete");
                    uint length = ((uint)lengthBytes[0] << 24) | ((uint)lengthBytes[1] << 16)
                        | ((uint)lengthBytes[2] << 8) | lengthBytes[3];
                    byte[] typeBytes = reader.ReadBytes(4);
                    Assert(typeBytes.Length == 4, "PNG chunk type must be complete");
                    string type = Encoding.ASCII.GetString(typeBytes);
                    Assert((long)length + 4 <= reader.BaseStream.Length - reader.BaseStream.Position,
                        "PNG chunk payload must be complete");
                    if (keep.Contains(type))
                    {
                        Assert(length <= Int32.MaxValue, "Metadata chunk must fit in memory");
                        byte[] bytes = reader.ReadBytes((int)length);
                        if (type == "iCCP")
                        {
                            int zero = Array.IndexOf(bytes, (byte)0);
                            int zlibStart = zero + 2;
                            Assert(zero >= 0 && zlibStart + 6 <= bytes.Length && bytes[zero + 1] == 0,
                                "iCCP must contain a compressed profile");
                            // .NET Framework DeflateStream expects raw DEFLATE, without zlib header/checksum.
                            using (var compressed = new MemoryStream(bytes, zlibStart + 2, bytes.Length - zlibStart - 6))
                            using (var deflate = new DeflateStream(compressed, CompressionMode.Decompress))
                            using (var profile = new MemoryStream())
                            {
                                deflate.CopyTo(profile);
                                bytes = profile.ToArray();
                            }
                            Assert(bytes.Length > 0, "Decoded ICC profile must not be empty");
                        }
                        Assert(!chunks.ContainsKey(type), "Display metadata must not contain duplicate " + type + " chunks");
                        chunks.Add(type, bytes);
                    }
                    else reader.BaseStream.Seek(length, SeekOrigin.Current);
                    reader.BaseStream.Seek(4, SeekOrigin.Current);
                    if (type == "IEND") break;
                }
            }
            return chunks;
        }

        static void ThrowsArgument(Action action, string message)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException(message);
        }

        static ResizeOptions Options(ResizeMode mode, decimal percent, int width)
        {
            return new ResizeOptions { Mode = mode, Percent = percent, Width = width };
        }

        static Result Compress(string source, ResizeOptions options, Size expected)
        {
            Result result = Engine.Compress(source, options);
            Assert(result != null && String.IsNullOrEmpty(result.Error), "Compression should succeed: " + source);
            Assert(!String.IsNullOrEmpty(result.Output) && File.Exists(result.Output), "A result PNG must exist");
            Assert(!String.Equals(Path.GetFullPath(source), Path.GetFullPath(result.Output), StringComparison.OrdinalIgnoreCase),
                "Output must not replace original");
            Assert(result.After == new FileInfo(result.Output).Length, "After count must match the saved PNG");
            using (var bitmap = new Bitmap(result.Output)) Equal(expected, bitmap.Size, "Saved PNG dimensions");
            return result;
        }

        static void AssertPixelsEqual(string first, string second, string message)
        {
            using (var a = new Bitmap(first))
            using (var b = new Bitmap(second))
            {
                Equal(a.Size, b.Size, message);
                for (int y = 0; y < a.Height; y++)
                    for (int x = 0; x < a.Width; x++)
                        Assert(a.GetPixel(x, y).ToArgb() == b.GetPixel(x, y).ToArgb(), message + " at " + x + "," + y);
            }
        }

        static void Equal(Size expected, Size actual, string message)
        {
            Assert(expected == actual, message + ": expected " + expected.Width + "x" + expected.Height
                + ", got " + actual.Width + "x" + actual.Height);
        }

        static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
