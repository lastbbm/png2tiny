using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace PNGOptimizer
{
    // Compile alongside PNGOptimizer.cs with /main:PNGOptimizer.ColorTests.
    // Usage: ColorTests.exe <test-output-root> <oxipng.exe> <pngquant.exe>
    internal static class ColorTests
    {
        private static int Main(string[] args)
        {
            if (args.Length != 3)
            {
                Console.Error.WriteLine("Usage: ColorTests.exe <test-output-root> <oxipng.exe> <pngquant.exe>");
                return 2;
            }

            try
            {
                Engine.Tool = Path.GetFullPath(args[1]);
                Engine.Quantizer = Path.GetFullPath(args[2]);
                string root = Path.Combine(Path.GetFullPath(args[0]), "color-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                string input = Path.Combine(root, "颜色 & 输入'");
                Directory.CreateDirectory(input);
                TestGradient(input);
                TestIndexed(input);
                TestCanvasPadding(input);
                Console.WriteLine("PASS: palette caps, alpha, resize, lossless mode, indexed pixels, original files and collision handling.");
                Console.WriteLine(root);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void TestGradient(string input)
        {
            string source = Path.Combine(input, "渐变 & 透明原图'.png");
            var size = new Size(192, 128);
            using (var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb))
            {
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        int alpha = x < 24 && y < 24 ? 0 : x < 80 ? 128 : 255;
                        bitmap.SetPixel(x, y, Color.FromArgb(alpha, x * 255 / (bitmap.Width - 1),
                            y * 255 / (bitmap.Height - 1), (x * 2 + y) % 256));
                    }
                bitmap.Save(source, ImageFormat.Png);
            }

            string sourceHash = Engine.HashFile(source);
            var original = new ResizeOptions();
            Result lossless = Engine.Compress(source, original, 0);
            AssertSamePixels(source, CheckOutput(source, lossless));
            AssertSamePixels(source, CheckOutput(source, Engine.Compress(source)));

            string firstOutput = null;
            string firstHash = null;
            foreach (int cap in new[] { 16, 32, 64, 128, 256 })
            {
                string output = CheckOutput(source, Engine.Compress(source, original, cap));
                CheckPalette(output, cap, true);
                CheckGradientAlpha(output, size);
                if (firstOutput == null)
                {
                    firstOutput = output;
                    firstHash = Engine.HashFile(output);
                }
                Console.WriteLine("PASS: cap " + cap + " at 192x128 with all alpha regions.");
            }

            var width = new ResizeOptions { Mode = ResizeMode.Width, Width = 73 };
            string resized = CheckOutput(source, Engine.Compress(source, width, 64));
            CheckPalette(resized, 64, true);
            CheckGradientAlpha(resized, new Size(73, 49));

            string retry = CheckOutput(source, Engine.Compress(source, original, 16));
            CheckPalette(retry, 16, true);
            Assert(!String.Equals(retry, firstOutput, StringComparison.OrdinalIgnoreCase), "Repeated 16-color output must use a fresh path");
            Assert(firstHash == Engine.HashFile(firstOutput), "Repeated compression overwrote the previous output");
            Assert(sourceHash == Engine.HashFile(source), "The original gradient PNG changed");
        }

        private static void TestIndexed(string input)
        {
            string source = Path.Combine(input, "既有调色板.png");
            using (var bitmap = new Bitmap(32, 16, PixelFormat.Format4bppIndexed))
            {
                ColorPalette palette = bitmap.Palette;
                for (int i = 0; i < palette.Entries.Length; i++)
                    palette.Entries[i] = Color.FromArgb(255, i * 17, (i * 31) % 256, (i * 71) % 256);
                bitmap.Palette = palette;
                var rectangle = new Rectangle(Point.Empty, bitmap.Size);
                BitmapData pixels = bitmap.LockBits(rectangle, ImageLockMode.WriteOnly, PixelFormat.Format4bppIndexed);
                try
                {
                    var row = new byte[bitmap.Width / 2];
                    for (int y = 0; y < bitmap.Height; y++)
                    {
                        for (int x = 0; x < row.Length; x++)
                            row[x] = (byte)(((x * 2 + y) % 16) << 4 | ((x * 2 + y + 1) % 16));
                        Marshal.Copy(row, 0, IntPtr.Add(pixels.Scan0, y * pixels.Stride), row.Length);
                    }
                }
                finally { bitmap.UnlockBits(pixels); }
                bitmap.Save(source, ImageFormat.Png);
            }

            CheckPalette(source, 16, false);
            string sourceHash = Engine.HashFile(source);
            string output = CheckOutput(source, Engine.Compress(source, new ResizeOptions(), 32));
            CheckPalette(output, 32, false);
            AssertSamePixels(source, output);
            Assert(sourceHash == Engine.HashFile(source), "The indexed original PNG changed");
        }

        private static void TestCanvasPadding(string input)
        {
            string source = Path.Combine(input, "近白渐变与单像素留边.png");
            var sourceSize = new Size(512, 384);
            using (var bitmap = new Bitmap(sourceSize.Width, sourceSize.Height, PixelFormat.Format24bppRgb))
            {
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        int red = 225 + x * 29 / (bitmap.Width - 1);
                        int green = 227 + y * 27 / (bitmap.Height - 1);
                        int blue = 231 + (x + y) * 23 / (bitmap.Width + bitmap.Height - 2);
                        bitmap.SetPixel(x, y, Color.FromArgb(red, green, blue));
                    }
                bitmap.Save(source, ImageFormat.Png);
            }

            string sourceHash = Engine.HashFile(source);
            var sideCanvas = new Size(sourceSize.Width + 2, sourceSize.Height);
            var rowCanvas = new Size(sourceSize.Width, sourceSize.Height + 2);
            CheckCanvasPadding(source, sideCanvas, new Rectangle(1, 0, sourceSize.Width, sourceSize.Height), CanvasBackground.White, 16);
            CheckCanvasPadding(source, rowCanvas, new Rectangle(0, 1, sourceSize.Width, sourceSize.Height), CanvasBackground.White, 256);
            CheckCanvasPadding(source, sideCanvas, new Rectangle(1, 0, sourceSize.Width, sourceSize.Height), CanvasBackground.Transparent, 16);
            Assert(sourceHash == Engine.HashFile(source), "Canvas color limiting changed the original gradient PNG");
            Console.WriteLine("PASS: one-pixel white borders at 16/256 colors and one-pixel transparent borders at 16 colors.");
        }

        private static void CheckCanvasPadding(string source, Size size, Rectangle content, CanvasBackground background, int cap)
        {
            var options = new ResizeOptions
            {
                Mode = ResizeMode.Canvas, CanvasWidth = size.Width, CanvasHeight = size.Height,
                CanvasBackground = background
            };
            bool transparent = background == CanvasBackground.Transparent;
            string output = CheckOutput(source, Engine.Compress(source, options, cap));
            CheckPalette(output, cap, transparent);
            using (var bitmap = new Bitmap(output))
            {
                Assert(bitmap.Size == size, "Indexed canvas must be " + size + ", got " + bitmap.Size);
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        if (content.Contains(x, y)) continue;
                        Color pixel = bitmap.GetPixel(x, y);
                        bool matches = transparent ? pixel.A == 0 : pixel.ToArgb() == Color.White.ToArgb();
                        if (!matches)
                            throw new InvalidOperationException(cap + "-color " + background + " canvas padding changed at "
                                + x + "," + y + ": " + pixel);
                    }
                // Both sampled points touch the padding, so an extra row or column of padding is detectable.
                Color first = bitmap.GetPixel(content.Left, content.Top);
                Color second = bitmap.GetPixel(content.Right - 1, content.Bottom - 1);
                Assert(first.A == 255 && second.A == 255 && first.ToArgb() != second.ToArgb(),
                    "The gradient must still fill the expected content bounds");
            }
        }

        private static string CheckOutput(string source, Result result)
        {
            Assert(result != null && String.IsNullOrEmpty(result.Error), "Compression failed for " + source);
            Assert(!String.IsNullOrEmpty(result.Output) && File.Exists(result.Output), "The output PNG is missing");
            Assert(!String.Equals(Path.GetFullPath(source), Path.GetFullPath(result.Output), StringComparison.OrdinalIgnoreCase),
                "Output must use a path different from the source");
            Assert(result.Before == new FileInfo(source).Length && result.After == new FileInfo(result.Output).Length,
                "Reported byte counts must match the actual files");
            return result.Output;
        }

        private static void CheckGradientAlpha(string output, Size expectedSize)
        {
            using (var bitmap = new Bitmap(output))
            {
                Assert(bitmap.Size == expectedSize, "Output dimensions must be " + expectedSize + ", got " + bitmap.Size);
                Assert(bitmap.GetPixel(1, 1).A == 0, "Fully transparent corner must stay transparent");
                int partial = bitmap.GetPixel(bitmap.Width / 4, bitmap.Height / 2).A;
                Assert(partial >= 96 && partial <= 160, "Partial alpha must be retained, got " + partial);
                Assert(bitmap.GetPixel(bitmap.Width * 3 / 4, bitmap.Height / 2).A == 255, "Opaque region must stay opaque");
            }
        }

        private static void CheckPalette(string file, int cap, bool requireTransparency)
        {
            using (var reader = new BinaryReader(File.OpenRead(file)))
            {
                Assert(reader.ReadBytes(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "Result has no PNG signature");
                bool isIndexed = false;
                bool hasTransparency = false;
                int paletteSize = 0;
                while (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    byte[] lengthBytes = reader.ReadBytes(4);
                    Assert(lengthBytes.Length == 4, "PNG chunk length is truncated");
                    uint length = ((uint)lengthBytes[0] << 24) | ((uint)lengthBytes[1] << 16) | ((uint)lengthBytes[2] << 8) | lengthBytes[3];
                    string type = Encoding.ASCII.GetString(reader.ReadBytes(4));
                    Assert(length + 4L <= reader.BaseStream.Length - reader.BaseStream.Position, "PNG chunk is truncated");

                    if (type == "IHDR")
                    {
                        Assert(length == 13, "PNG IHDR length must be 13 bytes");
                        isIndexed = reader.ReadBytes(13)[9] == 3;
                    }
                    else
                    {
                        if (type == "PLTE")
                        {
                            Assert(length <= 768 && length % 3 == 0, "Invalid PLTE chunk length");
                            paletteSize = (int)length / 3;
                        }
                        if (type == "tRNS") hasTransparency = length > 0;
                        reader.BaseStream.Seek(length, SeekOrigin.Current);
                    }
                    reader.BaseStream.Seek(4, SeekOrigin.Current);
                    if (type == "IEND") break;
                }

                Assert(isIndexed, "Requested color limits must produce indexed PNG color type 3");
                Assert(paletteSize > 0 && paletteSize <= cap, "Expected 1-" + cap + " palette entries, got " + paletteSize);
                if (requireTransparency) Assert(hasTransparency, "Palette PNG must retain transparency via tRNS");
            }
        }

        private static void AssertSamePixels(string source, string output)
        {
            using (var a = new Bitmap(source))
            using (var b = new Bitmap(output))
            {
                Assert(a.Size == b.Size, "Lossless output changed the dimensions");
                for (int y = 0; y < a.Height; y++)
                    for (int x = 0; x < a.Width; x++)
                        if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb())
                            throw new InvalidOperationException("Lossless output changed the pixel at " + x + "," + y);
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
