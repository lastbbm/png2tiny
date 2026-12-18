using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using Media = System.Windows.Media;
using PngImaging = System.Windows.Media.Imaging;

[assembly: System.Reflection.AssemblyTitle("png2tiny")]
[assembly: System.Reflection.AssemblyProduct("png2tiny")]
[assembly: System.Reflection.AssemblyDescription("本地 PNG 批量压缩和调整尺寸")]
[assembly: System.Reflection.AssemblyVersion("1.3.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.3.0.0")]

namespace PNGOptimizer
{
    internal enum ResizeMode { Original, Percent, Width, Canvas }
    internal enum CanvasBackground { Transparent, White }

    internal sealed class ResizeOptions
    {
        internal ResizeMode Mode = ResizeMode.Original;
        internal decimal Percent = 100M;
        internal int Width = 1280;
        internal int CanvasWidth = 1280;
        internal int CanvasHeight = 1280;
        internal CanvasBackground CanvasBackground = CanvasBackground.Transparent;

        internal ResizeOptions Clone()
        {
            return (ResizeOptions)MemberwiseClone();
        }

        internal Size CanvasSize()
        {
            if (CanvasWidth <= 0 || CanvasHeight <= 0)
                throw new ArgumentException("画布宽度和高度必须大于 0。");
            if ((long)CanvasWidth * CanvasHeight > int.MaxValue / 4)
                throw new ArgumentException("画布面积过大，请减小宽度或高度。");
            return new Size(CanvasWidth, CanvasHeight);
        }

        internal Size TargetSize(Size original)
        {
            if (original.Width <= 0 || original.Height <= 0) throw new ArgumentOutOfRangeException("original");
            if (Mode == ResizeMode.Original) return original;
            if (Mode == ResizeMode.Canvas) return CanvasSize();
            decimal width, height;
            if (Mode == ResizeMode.Percent)
            {
                if (Percent <= 0) throw new ArgumentOutOfRangeException("Percent", "缩放比例必须大于 0。");
                width = original.Width * Percent / 100M;
                height = original.Height * Percent / 100M;
            }
            else if (Mode == ResizeMode.Width)
            {
                if (Width <= 0) throw new ArgumentOutOfRangeException("Width", "输出宽度必须大于 0。");
                width = Width;
                height = (decimal)original.Height * Width / original.Width;
            }
            else throw new ArgumentOutOfRangeException("Mode");
            width = Math.Max(1M, Math.Round(width, 0, MidpointRounding.AwayFromZero));
            height = Math.Max(1M, Math.Round(height, 0, MidpointRounding.AwayFromZero));
            if (width > int.MaxValue || height > int.MaxValue) throw new ArgumentOutOfRangeException("Width", "目标尺寸过大，请减小宽度或比例。");
            return new Size((int)width, (int)height);
        }

        internal Rectangle ImageBounds(Size original, Size output)
        {
            if (Mode != ResizeMode.Canvas) return new Rectangle(Point.Empty, output);
            int width = output.Width;
            int height = output.Height;
            if ((long)original.Width * height > (long)original.Height * width)
                height = FitDimension(original.Height, original.Width, width);
            else
                width = FitDimension(original.Width, original.Height, height);
            return new Rectangle((output.Width - width) / 2, (output.Height - height) / 2, width, height);
        }

        private static int FitDimension(int original, int otherOriginal, int otherOutput)
        {
            return Math.Max(1, (int)Math.Round((decimal)original * otherOutput / otherOriginal, MidpointRounding.AwayFromZero));
        }

        internal bool WhiteCanvas { get { return Mode == ResizeMode.Canvas && CanvasBackground == CanvasBackground.White; } }

        internal string Summary
        {
            get
            {
                if (Mode == ResizeMode.Percent) return "比例 " + Percent.ToString("0.##") + "%";
                if (Mode == ResizeMode.Width) return "宽 " + Width + " 像素（保持比例）";
                if (Mode == ResizeMode.Canvas) return "画布 " + CanvasWidth + " × " + CanvasHeight + " 像素（" + (WhiteCanvas ? "白色" : "透明") + "）";
                return "原始尺寸";
            }
        }
    }

    internal sealed class BatchRequest
    {
        internal string[] Paths;
        internal ResizeOptions Options;
        internal int ColorLimit;
    }

    internal sealed class Result
    {
        public string Source, Output, Error;
        public long Before, After;
        public int Width, Height;
        public bool Resized;
    }

    internal static class Engine
    {
        internal static string Tool = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "oxipng.exe");
        internal static string Quantizer = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pngquant.exe");

        internal static Size ReadSize(string file)
        {
            using (var input = new BinaryReader(File.OpenRead(file)))
            {
                byte[] header = input.ReadBytes(24);
                if (header.Length != 24 || !header.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) || Encoding.ASCII.GetString(header, 12, 4) != "IHDR")
                    throw new InvalidDataException("文件不是有效的 PNG 图片。");
                uint width = ((uint)header[16] << 24) | ((uint)header[17] << 16) | ((uint)header[18] << 8) | header[19];
                uint height = ((uint)header[20] << 24) | ((uint)header[21] << 16) | ((uint)header[22] << 8) | header[23];
                if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue) throw new InvalidDataException("PNG 图片尺寸无效。");
                return new Size((int)width, (int)height);
            }
        }

        internal static string HashFile(string file)
        {
            using (SHA256 hash = SHA256.Create())
            using (Stream stream = File.OpenRead(file))
                return Convert.ToBase64String(hash.ComputeHash(stream));
        }

        private static string PixelHash(string file, out Size size)
        {
            using (Bitmap bitmap = new Bitmap(file))
            {
                size = bitmap.Size;
                Rectangle rect = new Rectangle(Point.Empty, bitmap.Size);
                using (Bitmap pixels = bitmap.Clone(rect, PixelFormat.Format32bppArgb))
                using (SHA256 hash = SHA256.Create())
                {
                    BitmapData data = pixels.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        byte[] row = new byte[checked(bitmap.Width * 4)];
                        for (int y = 0; y < bitmap.Height; y++)
                        {
                            Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                            hash.TransformBlock(row, 0, row.Length, row, 0);
                        }
                        hash.TransformFinalBlock(new byte[0], 0, 0);
                        return Convert.ToBase64String(hash.Hash);
                    }
                    finally { pixels.UnlockBits(data); }
                }
            }
        }

        private static Dictionary<string, byte[]> DisplayChunks(string file)
        {
            var result = new Dictionary<string, byte[]>();
            var keep = new HashSet<string>(new[] { "iCCP", "gAMA", "cHRM", "sRGB", "pHYs", "cICP", "eXIf" });
            using (BinaryReader input = new BinaryReader(File.OpenRead(file)))
            {
                byte[] signature = input.ReadBytes(8);
                if (!signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                    throw new InvalidDataException("文件不是有效的 PNG 图片。");
                while (input.BaseStream.Position < input.BaseStream.Length)
                {
                    byte[] count = input.ReadBytes(4);
                    if (count.Length != 4) throw new InvalidDataException("PNG 文件不完整。");
                    uint length = ((uint)count[0] << 24) | ((uint)count[1] << 16) | ((uint)count[2] << 8) | count[3];
                    string type = Encoding.ASCII.GetString(input.ReadBytes(4));
                    if ((long)length + 4 > input.BaseStream.Length - input.BaseStream.Position)
                        throw new InvalidDataException("PNG 数据块不完整。");
                    if (keep.Contains(type))
                    {
                        if (length > int.MaxValue) throw new InvalidDataException("PNG 色彩数据过大。");
                        byte[] bytes = input.ReadBytes((int)length);
                        if (type == "iCCP")
                        {
                            int zero = Array.IndexOf(bytes, (byte)0);
                            int start = zero + 2;
                            if (zero < 0 || start + 6 > bytes.Length)
                                throw new InvalidDataException("PNG 色彩配置无效。");
                            using (var raw = new MemoryStream(bytes, start + 2, bytes.Length - start - 6))
                            using (var deflate = new DeflateStream(raw, CompressionMode.Decompress))
                            using (var expanded = new MemoryStream())
                            {
                                deflate.CopyTo(expanded);
                                bytes = expanded.ToArray();
                            }
                        }
                        result[type] = bytes;
                    }
                    else input.BaseStream.Seek(length, SeekOrigin.Current);
                    input.BaseStream.Seek(4, SeekOrigin.Current);
                    if (type == "IEND") break;
                }
            }
            return result;
        }

        private static void Verify(string original, string output)
        {
            Size before, after;
            string beforeHash = PixelHash(original, out before);
            string afterHash = PixelHash(output, out after);
            if (before != after || beforeHash != afterHash)
                throw new InvalidDataException("像素检查未通过，已保留原图。");
            var a = DisplayChunks(original);
            var b = DisplayChunks(output);
            if (a.Count != b.Count || a.Any(x => !b.ContainsKey(x.Key) || !x.Value.SequenceEqual(b[x.Key])))
                throw new InvalidDataException("色彩或尺寸信息检查未通过，已保留原图。");
        }

        private static void CleanPublishingText(string source, string destination)
        {
            var drop = new HashSet<string>(new[] { "iTXt", "tEXt", "zTXt", "tIME" });
            using (BinaryReader input = new BinaryReader(File.OpenRead(source)))
            using (BinaryWriter output = new BinaryWriter(new FileStream(destination, FileMode.CreateNew)))
            {
                byte[] signature = input.ReadBytes(8);
                if (!signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                    throw new InvalidDataException("文件不是有效的 PNG 图片。");
                output.Write(signature);
                byte[] buffer = new byte[65536];
                while (input.BaseStream.Position < input.BaseStream.Length)
                {
                    byte[] count = input.ReadBytes(4), typeBytes = input.ReadBytes(4);
                    if (count.Length != 4 || typeBytes.Length != 4) throw new InvalidDataException("PNG 文件不完整。");
                    uint length = ((uint)count[0] << 24) | ((uint)count[1] << 16) | ((uint)count[2] << 8) | count[3];
                    long remaining = (long)length + 4;
                    if (remaining > input.BaseStream.Length - input.BaseStream.Position)
                        throw new InvalidDataException("PNG 数据块不完整。");
                    string type = Encoding.ASCII.GetString(typeBytes);
                    if (drop.Contains(type)) input.BaseStream.Seek(remaining, SeekOrigin.Current);
                    else
                    {
                        output.Write(count);
                        output.Write(typeBytes);
                        while (remaining > 0)
                        {
                            int received = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                            if (received == 0) throw new EndOfStreamException();
                            output.Write(buffer, 0, received);
                            remaining -= received;
                        }
                    }
                    if (type == "IEND") break;
                }
            }
        }

        private static List<byte[]> ResizeMetadata(string source)
        {
            var keep = new HashSet<string>(new[] { "iCCP", "gAMA", "cHRM", "sRGB", "pHYs", "cICP" });
            var chunks = new List<byte[]>();
            using (var input = new BinaryReader(File.OpenRead(source)))
            {
                input.BaseStream.Seek(8, SeekOrigin.Begin);
                while (input.BaseStream.Position < input.BaseStream.Length)
                {
                    byte[] count = input.ReadBytes(4), typeBytes = input.ReadBytes(4);
                    if (count.Length != 4 || typeBytes.Length != 4) throw new InvalidDataException("PNG 文件不完整。");
                    uint length = ((uint)count[0] << 24) | ((uint)count[1] << 16) | ((uint)count[2] << 8) | count[3];
                    string type = Encoding.ASCII.GetString(typeBytes);
                    if ((long)length + 4 > input.BaseStream.Length - input.BaseStream.Position) throw new InvalidDataException("PNG 数据块不完整。");
                    if (type == "acTL") throw new NotSupportedException("这张图片是动画 PNG，请选择保持原始尺寸。");
                    if (keep.Contains(type))
                    {
                        if (length > int.MaxValue - 12) throw new InvalidDataException("PNG 色彩数据过大。");
                        byte[] chunk = new byte[(int)length + 12];
                        Buffer.BlockCopy(count, 0, chunk, 0, 4);
                        Buffer.BlockCopy(typeBytes, 0, chunk, 4, 4);
                        byte[] payload = input.ReadBytes((int)length + 4);
                        Buffer.BlockCopy(payload, 0, chunk, 8, payload.Length);
                        chunks.Add(chunk);
                    }
                    else input.BaseStream.Seek((long)length + 4, SeekOrigin.Current);
                    if (type == "IEND") break;
                }
            }
            var display = DisplayChunks(source);
            byte[] profile;
            if (display.TryGetValue("iCCP", out profile) && (profile.Length < 20 || Encoding.ASCII.GetString(profile, 16, 4) != "RGB "))
                throw new NotSupportedException("这张图片的色彩配置暂不支持缩放，请选择保持原始尺寸。");
            return chunks;
        }

        private static void RenderPng(string source, string destination, Size target, Rectangle imageBounds, bool whiteCanvas)
        {
            List<byte[]> metadata = ResizeMetadata(source);
            using (Stream input = File.OpenRead(source))
            using (Image original = Image.FromStream(input, false, true))
            using (var resized = new Bitmap(target.Width, target.Height, PixelFormat.Format32bppArgb))
            using (var encoded = new MemoryStream())
            {
                if (original.HorizontalResolution > 0 && original.VerticalResolution > 0)
                    resized.SetResolution(original.HorizontalResolution, original.VerticalResolution);
                using (Graphics graphics = Graphics.FromImage(resized))
                using (var attributes = new ImageAttributes())
                {
                    graphics.Clear(whiteCanvas ? Color.White : Color.Transparent);
                    graphics.CompositingMode = whiteCanvas ? CompositingMode.SourceOver : CompositingMode.SourceCopy;
                    graphics.CompositingQuality = whiteCanvas ? CompositingQuality.AssumeLinear : CompositingQuality.HighQuality;
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    graphics.DrawImage(original, imageBounds, 0, 0, original.Width, original.Height, GraphicsUnit.Pixel, attributes);
                }
                resized.Save(encoded, ImageFormat.Png);
                WriteWithColorMetadata(encoded, destination, metadata);
            }
        }

        // Add the padding after quantization so it cannot pick up a tint or opacity.
        private static void PadIndexedPng(string source, string destination, Size canvas, Rectangle content, bool white, int colorLimit)
        {
            PngImaging.BitmapFrame frame;
            using (var input = File.OpenRead(source))
            {
                var decoder = new PngImaging.PngBitmapDecoder(input,
                    PngImaging.BitmapCreateOptions.PreservePixelFormat | PngImaging.BitmapCreateOptions.IgnoreColorProfile,
                    PngImaging.BitmapCacheOption.OnLoad);
                frame = decoder.Frames[0];
            }
            int depth = frame.Format.BitsPerPixel;
            if (frame.Palette == null || (depth != 1 && depth != 2 && depth != 4 && depth != 8) ||
                frame.PixelWidth != content.Width || frame.PixelHeight != content.Height)
                throw new InvalidDataException("无法在画布上放置限色后的图片。");

            var colors = frame.Palette.Colors.ToList();
            Media.Color background = white ? Media.Colors.White : Media.Color.FromArgb(0, 0, 0, 0);
            int backgroundIndex = colors.FindIndex(color => white ? color == background : color.A == 0);
            if (backgroundIndex < 0)
            {
                if (colors.Count < colorLimit)
                {
                    backgroundIndex = colors.Count;
                    colors.Add(background);
                }
                else
                {
                    // pngquant needs at least two colors even when one of two is reserved.
                    backgroundIndex = colors.Count - 1;
                    colors[backgroundIndex] = background;
                }
            }

            var pixels = new byte[checked(canvas.Width * canvas.Height)];
            if (backgroundIndex != 0)
                for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)backgroundIndex;
            int stride = (content.Width * depth + 7) / 8;
            var indexed = new byte[checked(stride * content.Height)];
            frame.CopyPixels(indexed, stride, 0);
            for (int y = 0; y < content.Height; y++)
            {
                int from = y * stride;
                int to = (content.Y + y) * canvas.Width + content.X;
                if (depth == 8)
                    Buffer.BlockCopy(indexed, from, pixels, to, content.Width);
                else
                    for (int x = 0; x < content.Width; x++)
                    {
                        int bit = x * depth;
                        pixels[to + x] = (byte)((indexed[from + bit / 8] >> (8 - depth - bit % 8)) & ((1 << depth) - 1));
                    }
            }

            var bitmap = PngImaging.BitmapSource.Create(canvas.Width, canvas.Height, 96, 96, Media.PixelFormats.Indexed8,
                new PngImaging.BitmapPalette(colors), pixels, canvas.Width);
            var encoder = new PngImaging.PngBitmapEncoder();
            encoder.Frames.Add(PngImaging.BitmapFrame.Create(bitmap));
            using (var encoded = new MemoryStream())
            {
                encoder.Save(encoded);
                WriteWithColorMetadata(encoded, destination, ResizeMetadata(source));
            }
        }

        private static void WriteWithColorMetadata(Stream encoded, string destination, List<byte[]> metadata)
        {
            encoded.Position = 0;
            using (var reader = new BinaryReader(encoded, Encoding.UTF8, true))
            using (var writer = new BinaryWriter(new FileStream(destination, FileMode.CreateNew)))
            {
                writer.Write(reader.ReadBytes(8));
                // Replace encoder defaults with source color/DPI data, before any image data.
                var colorTypes = new HashSet<string>(new[] { "iCCP", "gAMA", "cHRM", "sRGB", "pHYs", "cICP", "eXIf" });
                while (encoded.Position < encoded.Length)
                {
                    byte[] count = reader.ReadBytes(4), typeBytes = reader.ReadBytes(4);
                    uint length = ((uint)count[0] << 24) | ((uint)count[1] << 16) | ((uint)count[2] << 8) | count[3];
                    string type = Encoding.ASCII.GetString(typeBytes);
                    byte[] payload = reader.ReadBytes(checked((int)length + 4));
                    if (!colorTypes.Contains(type))
                    {
                        writer.Write(count); writer.Write(typeBytes); writer.Write(payload);
                    }
                    if (type == "IHDR") foreach (byte[] chunk in metadata) writer.Write(chunk);
                    if (type == "IEND") break;
                }
            }
        }

        internal static Result Compress(string source)
        {
            return Compress(source, new ResizeOptions());
        }

        internal static Result Compress(string source, ResizeOptions options)
        {
            return Compress(source, options, 0);
        }

        // Returns zero for non-indexed PNGs and identifies formats that cannot be requantized.
        private static int PaletteCount(string file, out string quantizationError)
        {
            quantizationError = null;
            using (var input = new BinaryReader(File.OpenRead(file)))
            {
                input.BaseStream.Seek(8, SeekOrigin.Begin);
                bool indexed = false;
                int palette = 0;
                while (input.BaseStream.Position < input.BaseStream.Length)
                {
                    byte[] count = input.ReadBytes(4), name = input.ReadBytes(4);
                    if (count.Length != 4 || name.Length != 4) throw new InvalidDataException("PNG 文件不完整。");
                    uint length = ((uint)count[0] << 24) | ((uint)count[1] << 16) | ((uint)count[2] << 8) | count[3];
                    long next = input.BaseStream.Position + length + 4;
                    if (next > input.BaseStream.Length) throw new InvalidDataException("PNG 数据块不完整。");
                    string type = Encoding.ASCII.GetString(name);
                    if (type == "IHDR")
                    {
                        if (length != 13) throw new InvalidDataException("PNG 图片头无效。");
                        input.BaseStream.Seek(9, SeekOrigin.Current);
                        indexed = input.ReadByte() == 3;
                    }
                    else if (type == "PLTE" && indexed)
                    {
                        if (length == 0 || length > 768 || length % 3 != 0) throw new InvalidDataException("PNG 调色板无效。");
                        palette = (int)length / 3;
                    }
                    else if (type == "acTL")
                        quantizationError = "动画 PNG 请在颜色设置中选择「保留原色」。";
                    else if (quantizationError == null && (type == "cICP" || type == "mDCV" || type == "cLLI"))
                        quantizationError = "这张 PNG 带有特殊色彩信息，请在颜色设置中选择「保留原色」。";
                    else if (type == "IEND" || type == "IDAT") break;
                    input.BaseStream.Position = next;
                }
                return palette;
            }
        }

        private static void VerifyPalette(string file, int colorLimit)
        {
            string unused;
            int count = PaletteCount(file, out unused);
            if (count == 0 || count > colorLimit)
                throw new InvalidDataException("输出颜色数量检查未通过。");
        }

        private static void RunTool(string executable, string arguments, string errorPrefix)
        {
            var info = new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (Process process = Process.Start(info))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                string messages = stdout.Result + stderr.Result;
                if (process.ExitCode != 0) throw new InvalidOperationException(errorPrefix + messages.Trim());
            }
        }

        internal static Result Compress(string source, ResizeOptions options, int colorLimit)
        {
            if (!File.Exists(Tool)) throw new FileNotFoundException("压缩程序缺失，请重新安装。", Tool);
            if (colorLimit != 0 && (colorLimit < 2 || colorLimit > 256)) throw new ArgumentOutOfRangeException("colorLimit");
            Size originalSize = ReadSize(source);
            Size targetSize = options.TargetSize(originalSize);
            Rectangle imageBounds = options.ImageBounds(originalSize, targetSize);
            bool resize = targetSize != originalSize;
            bool render = resize || options.WhiteCanvas;
            string quantizationError = null;
            int originalPalette = colorLimit > 0 ? PaletteCount(source, out quantizationError) : 0;
            bool quantize = colorLimit > 0 && (render || originalPalette == 0 || originalPalette > colorLimit);
            bool indexedPadding = quantize && imageBounds.Size != targetSize;
            if (quantize && quantizationError != null) throw new NotSupportedException(quantizationError);
            if (quantize && !File.Exists(Quantizer)) throw new FileNotFoundException("限色程序缺失，请重新安装。", Quantizer);
            string folder = Path.Combine(Path.GetDirectoryName(source), "PNG压缩");
            Directory.CreateDirectory(folder);
            string prefix = Path.Combine(folder, ".png-" + Guid.NewGuid().ToString("N"));
            string temporary = prefix + ".tmp.png";
            string cleaned = prefix + ".clean.png";
            string quantized = prefix + ".palette.png";
            string padded = prefix + ".canvas.png";
            var result = new Result { Source = source, Before = new FileInfo(source).Length, Width = targetSize.Width, Height = targetSize.Height, Resized = resize };
            string sourceHash = HashFile(source);
            try
            {
                // Keep color profiles, gamma, resolution and EXIF; strip only publishing text/history.
                if (indexedPadding)
                    RenderPng(source, cleaned, imageBounds.Size, new Rectangle(Point.Empty, imageBounds.Size), options.WhiteCanvas);
                else if (render) RenderPng(source, cleaned, targetSize, imageBounds, options.WhiteCanvas);
                else CleanPublishingText(source, cleaned);
                string baseline = cleaned;
                if (quantize)
                {
                    // pngquant can convert embedded profiles to sRGB. Keep the
                    // encoder's color labels together with its new palette.
                    int contentLimit = indexedPadding ? Math.Max(2, colorLimit - 1) : colorLimit;
                    RunTool(Quantizer, "--speed 1 --floyd=0.45 --output \"" + quantized + "\" " + contentLimit + " -- \"" + cleaned + "\"", "限色失败：");
                    VerifyPalette(quantized, contentLimit);
                    baseline = quantized;
                    if (indexedPadding)
                    {
                        PadIndexedPng(quantized, padded, targetSize, imageBounds, options.WhiteCanvas, colorLimit);
                        baseline = padded;
                    }
                }
                string paletteFlags = colorLimit > 0 ? " --nc" : "";
                RunTool(Tool, "-o 4 --threads 2 --timeout 120" + paletteFlags + " --out \"" + temporary + "\" -- \"" + baseline + "\"", "压缩失败：");
                if (!File.Exists(temporary) || new FileInfo(temporary).Length > new FileInfo(baseline).Length)
                    File.Copy(baseline, temporary, true);
                if (colorLimit > 0) VerifyPalette(temporary, colorLimit);
                Verify(quantize || render ? baseline : source, temporary);
                if (ReadSize(temporary) != targetSize) throw new InvalidDataException("输出尺寸检查未通过，已保留原图。");
                if (HashFile(source) != sourceHash)
                    throw new IOException("处理期间原图发生变化，请重新添加后重试。");
                string basename = Path.GetFileNameWithoutExtension(source);
                for (int number = 0; ; number++)
                {
                    string name = basename + (number == 0 ? "" : " (" + number + ")") + ".png";
                    string destination = Path.Combine(folder, name);
                    try { File.Move(temporary, destination); result.Output = destination; break; }
                    catch (IOException) { if (!File.Exists(destination)) throw; }
                }
                result.After = new FileInfo(result.Output).Length;
                return result;
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                if (File.Exists(cleaned)) File.Delete(cleaned);
                if (File.Exists(quantized)) File.Delete(quantized);
                if (File.Exists(padded)) File.Delete(padded);
            }
        }

        internal static string Bytes(long bytes)
        {
            return bytes >= 1048576 ? (bytes / 1048576.0).ToString("0.00") + " MB" : (bytes / 1024.0).ToString("0.0") + " KB";
        }
    }

    internal sealed class SizeSettingsDialog : Form
    {
        readonly RadioButton original = new RadioButton(), percent = new RadioButton(), width = new RadioButton(), canvas = new RadioButton();
        readonly NumericUpDown percentValue = new NumericUpDown(), widthValue = new NumericUpDown();
        readonly NumericUpDown canvasWidth = new NumericUpDown(), canvasHeight = new NumericUpDown();
        readonly Panel canvasBackgroundChoices = new Panel();
        readonly RadioButton transparent = new RadioButton(), white = new RadioButton();
        readonly Label preview = new Label();
        readonly Size? sample;
        internal ResizeOptions Options;

        internal SizeSettingsDialog(ResizeOptions current, Size? sampleSize)
        {
            sample = sampleSize;
            Options = current.Clone();
            Text = "尺寸设置";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9F);
            ClientSize = new Size(540, 360);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;
            original.Text = "保持原始尺寸（仅压缩）";
            original.SetBounds(22, 20, 455, 28);
            percent.Text = "按比例缩放";
            percent.SetBounds(22, 64, 155, 28);
            percentValue.SetBounds(190, 64, 110, 28);
            percentValue.DecimalPlaces = 2;
            percentValue.Minimum = 0.01M;
            percentValue.Maximum = 1000M;
            percentValue.Increment = 5M;
            percentValue.Value = Math.Min(1000M, Math.Max(0.01M, current.Percent));
            width.Text = "按宽度输出";
            width.SetBounds(22, 108, 155, 28);
            widthValue.SetBounds(190, 108, 110, 28);
            widthValue.Minimum = 1;
            widthValue.Maximum = 100000;
            widthValue.Increment = 100;
            widthValue.Value = Math.Min(100000, Math.Max(1, current.Width));
            var percentUnit = new Label { Text = "%", Location = new Point(312, 69), AutoSize = true };
            var widthUnit = new Label { Text = "像素（保持比例）", Location = new Point(312, 113), AutoSize = true };
            canvas.Text = "自定义画布尺寸";
            canvas.SetBounds(22, 152, 165, 28);
            var canvasWidthLabel = new Label { Text = "宽", Location = new Point(190, 157), AutoSize = true };
            var canvasHeightLabel = new Label { Text = "高", Location = new Point(316, 157), AutoSize = true };
            var canvasUnit = new Label { Text = "像素", Location = new Point(443, 157), AutoSize = true };
            ConfigureCanvasDimension(canvasWidth, "画布宽度（像素）", current.CanvasWidth, 214);
            ConfigureCanvasDimension(canvasHeight, "画布高度（像素）", current.CanvasHeight, 340);
            canvasBackgroundChoices.SetBounds(190, 184, 310, 29);
            var backgroundLabel = new Label { Text = "画布背景", Location = new Point(0, 7), AutoSize = true };
            transparent.Text = "透明";
            transparent.SetBounds(74, 0, 71, 28);
            white.Text = "白色";
            white.SetBounds(153, 0, 71, 28);
            canvasBackgroundChoices.Controls.AddRange(new Control[] { backgroundLabel, transparent, white });
            white.Checked = current.CanvasBackground == CanvasBackground.White;
            transparent.Checked = !white.Checked;
            preview.SetBounds(22, 223, 496, 44);
            preview.ForeColor = Color.FromArgb(28, 106, 211);
            var note = new Label { Text = "应用于列表内的全部图片。", ForeColor = Color.DimGray, Location = new Point(22, 273), Size = new Size(496, 24) };
            var apply = new Button { Text = "确定", Location = new Point(324, 310), Size = new Size(90, 32) };
            var cancel = new Button { Text = "取消", Location = new Point(428, 310), Size = new Size(90, 32), DialogResult = DialogResult.Cancel };
            Controls.AddRange(new Control[] { original, percent, percentValue, percentUnit, width, widthValue, widthUnit,
                canvas, canvasWidthLabel, canvasWidth, canvasHeightLabel, canvasHeight, canvasUnit, canvasBackgroundChoices, preview, note, apply, cancel });
            AcceptButton = apply;
            CancelButton = cancel;
            apply.Click += delegate
            {
                ResizeOptions selected = ReadOptions();
                try { selected.TargetSize(sample ?? new Size(1, 1)); }
                catch (ArgumentException error) { MessageBox.Show(this, error.Message, "尺寸设置", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                Options = selected; DialogResult = DialogResult.OK; Close();
            };
            foreach (RadioButton radio in new[] { original, percent, width, canvas, transparent, white })
                radio.CheckedChanged += delegate { UpdatePreview(); };
            foreach (NumericUpDown control in new[] { percentValue, widthValue, canvasWidth, canvasHeight })
                control.ValueChanged += delegate { UpdatePreview(); };
            var modes = new[] { original, percent, width, canvas };
            modes[(int)current.Mode].Checked = true;
            UpdatePreview();
        }

        static void ConfigureCanvasDimension(NumericUpDown control, string name, int value, int x)
        {
            control.SetBounds(x, 152, 88, 28);
            control.AccessibleName = name;
            control.Minimum = 1;
            control.Maximum = 100000;
            control.Value = Math.Min(100000, Math.Max(1, value));
        }

        ResizeOptions ReadOptions()
        {
            ResizeMode mode = ResizeMode.Original;
            if (percent.Checked) mode = ResizeMode.Percent;
            if (width.Checked) mode = ResizeMode.Width;
            if (canvas.Checked) mode = ResizeMode.Canvas;
            return new ResizeOptions
            {
                Mode = mode,
                Percent = percentValue.Value,
                Width = (int)widthValue.Value,
                CanvasWidth = (int)canvasWidth.Value,
                CanvasHeight = (int)canvasHeight.Value,
                CanvasBackground = white.Checked ? CanvasBackground.White : CanvasBackground.Transparent
            };
        }

        void UpdatePreview()
        {
            percentValue.Enabled = percent.Checked;
            widthValue.Enabled = width.Checked;
            canvasWidth.Enabled = canvasHeight.Enabled = canvasBackgroundChoices.Enabled = canvas.Checked;
            ResizeOptions options = ReadOptions();
            try
            {
                if (canvas.Checked)
                {
                    Size target = options.CanvasSize();
                    string placement = "图片等比例缩放并居中。";
                    if (sample.HasValue)
                    {
                        Rectangle bounds = options.ImageBounds(sample.Value, target);
                        placement = "首张图片缩放至 " + bounds.Width + " × " + bounds.Height + " 像素并居中。";
                    }
                    preview.Text = "输出画布 " + target.Width + " × " + target.Height + " 像素 · " + (white.Checked ? "白色" : "透明") + "背景" + Environment.NewLine + placement;
                }
                else if (sample.HasValue)
                {
                    Size target = options.TargetSize(sample.Value);
                    preview.Text = "首张预览  " + sample.Value.Width + " × " + sample.Value.Height + " → " + target.Width + " × " + target.Height + " 像素";
                }
                else preview.Text = "按比例缩放宽高，指定宽度时自动计算高度。";
            }
            catch (ArgumentException error)
            {
                preview.Text = error.Message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
            }
        }

        internal void SavePreview(string path)
        {
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Show();
            Application.DoEvents();
            using (Bitmap bitmap = new Bitmap(Width, Height)) { DrawToBitmap(bitmap, new Rectangle(Point.Empty, Size)); bitmap.Save(path, ImageFormat.Png); }
            Close();
        }
    }

    internal sealed class ColorSettingsDialog : Form
    {
        internal const int DefaultColorLimit = 256;
        static readonly int[] Limits = { DefaultColorLimit, 128, 64, 32, 16, 0 };
        readonly ComboBox palette = new ComboBox();

        internal int ColorLimit { get { return Limits[palette.SelectedIndex]; } }

        internal static string Summary(int limit)
        {
            return limit == 0 ? "保留原色（无损）" : "最多 " + limit + " 色";
        }

        internal ColorSettingsDialog(int current)
        {
            Text = "颜色设置";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9F);
            ClientSize = new Size(456, 203);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;

            var label = new Label { Text = "输出颜色", AutoSize = true, Location = new Point(22, 28) };
            palette.SetBounds(108, 24, 326, 28);
            palette.AccessibleName = label.Text;
            palette.DropDownStyle = ComboBoxStyle.DropDownList;
            foreach (int limit in Limits)
                palette.Items.Add(Summary(limit) + (limit == DefaultColorLimit ? "（推荐）" : ""));
            var description = new Label { ForeColor = Color.DimGray, Location = new Point(22, 72), Size = new Size(412, 53) };
            palette.SelectedIndexChanged += delegate
            {
                description.Text = ColorLimit == 0
                    ? "按当前尺寸设置输出，不限制颜色数量。"
                    : "合并相近颜色以减小文件。颜色越少，渐变和半透明效果越容易出现变化。";
            };
            palette.SelectedIndex = Math.Max(0, Array.IndexOf(Limits, current));
            var apply = new Button { Text = "确定", Location = new Point(240, 149), Size = new Size(90, 32), DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", Location = new Point(344, 149), Size = new Size(90, 32), DialogResult = DialogResult.Cancel };
            Controls.AddRange(new Control[] { label, palette, description, apply, cancel });
            AcceptButton = apply;
            CancelButton = cancel;
        }

        internal void SavePreview(string path)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Show();
            Application.DoEvents();
            using (Bitmap bitmap = new Bitmap(Width, Height)) { DrawToBitmap(bitmap, new Rectangle(Point.Empty, Size)); bitmap.Save(path, ImageFormat.Png); }
            Close();
        }
    }

    internal sealed class MainWindow : Form
    {
        readonly DataGridView grid = new DataGridView();
        readonly Label status = new Label();
        readonly Label hint = new Label();
        readonly ProgressBar progress = new ProgressBar();
        readonly Button addFiles = new Button(), addFolder = new Button(), clear = new Button();
        readonly Button start = new Button(), cancel = new Button(), open = new Button();
        readonly Button colorSettings = new Button(), sizeSettings = new Button();
        readonly Label outputNote = new Label();
        readonly CheckBox recursive = new CheckBox();
        readonly BackgroundWorker worker = new BackgroundWorker();
        readonly List<string> files = new List<string>();
        readonly List<Result> results = new List<Result>();
        readonly HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool closing;
        int failed;
        ResizeOptions resizeOptions = new ResizeOptions();
        int colorLimit = ColorSettingsDialog.DefaultColorLimit;

        internal MainWindow(string[] paths)
        {
            Text = "png2tiny";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9F);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(860, 590);
            MinimumSize = new Size(780, 520);
            BackColor = Color.White;
            AllowDrop = true;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22, 16, 22, 18), ColumnCount = 1, RowCount = 7 };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            Controls.Add(layout);
            layout.Controls.Add(new Label { Text = "png2tiny", Font = new Font(Font.FontFamily, 19F, FontStyle.Bold), Dock = DockStyle.Fill, AutoSize = false }, 0, 0);
            layout.Controls.Add(new Label { Text = "支持设置颜色数量和输出尺寸 · 图片在本机处理", ForeColor = Color.FromArgb(95, 105, 115), Dock = DockStyle.Fill }, 0, 1);

            var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            Configure(addFiles, "添加图片…", 112);
            Configure(addFolder, "添加文件夹…", 122);
            Configure(clear, "清空列表", 100);
            recursive.Text = "包含子文件夹";
            recursive.AutoSize = true;
            recursive.Margin = new Padding(14, 8, 0, 0);
            toolbar.Controls.AddRange(new Control[] { addFiles, addFolder, clear, recursive });
            layout.Controls.Add(toolbar, 0, 2);

            var queue = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 0, 0, 8), ColumnCount = 1, RowCount = 2 };
            queue.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            queue.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            grid.Dock = DockStyle.Fill;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.BackgroundColor = Color.FromArgb(247, 249, 251);
            grid.BorderStyle = BorderStyle.FixedSingle;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.RowTemplate.Height = 30;
            grid.AllowDrop = true;
            grid.Columns.Add("file", "图片");
            grid.Columns.Add("before", "原大小");
            grid.Columns.Add("after", "输出大小");
            grid.Columns.Add("dimensions", "输出尺寸");
            grid.Columns.Add("state", "状态");
            grid.Columns[0].FillWeight = 44;
            grid.Columns[1].FillWeight = 13;
            grid.Columns[2].FillWeight = 13;
            grid.Columns[3].FillWeight = 18;
            grid.Columns[4].FillWeight = 21;
            foreach (DataGridViewColumn column in grid.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;
            hint.Text = "将 PNG 图片或文件夹拖到下方列表，或点击上方按钮添加";
            hint.AutoSize = false;
            hint.Dock = DockStyle.Fill;
            hint.TextAlign = ContentAlignment.MiddleLeft;
            hint.ForeColor = Color.FromArgb(100, 112, 125);
            hint.BackColor = Color.White;
            hint.AllowDrop = true;
            queue.Controls.Add(hint, 0, 0);
            queue.Controls.Add(grid, 0, 1);
            layout.Controls.Add(queue, 0, 3);
            outputNote.Dock = DockStyle.Fill;
            outputNote.ForeColor = Color.FromArgb(95, 105, 115);
            outputNote.AutoEllipsis = true;
            RefreshOutputNote();
            layout.Controls.Add(outputNote, 0, 4);
            status.Text = "请添加 PNG 图片";
            status.Dock = DockStyle.Fill;
            status.AutoEllipsis = true;
            var information = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
            information.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            information.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
            information.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
            Configure(colorSettings, "颜色设置", 110);
            colorSettings.Height = 28;
            Configure(sizeSettings, "尺寸设置", 110);
            sizeSettings.Height = 28;
            information.Controls.Add(status, 0, 0);
            information.Controls.Add(colorSettings, 1, 0);
            information.Controls.Add(sizeSettings, 2, 0);
            layout.Controls.Add(information, 0, 5);
            var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            progress.Dock = DockStyle.Fill;
            progress.Margin = new Padding(0, 9, 15, 10);
            Configure(start, "开始压缩", 108);
            start.BackColor = Color.FromArgb(28, 106, 211);
            start.ForeColor = Color.White;
            start.FlatStyle = FlatStyle.Flat;
            start.FlatAppearance.BorderSize = 0;
            Configure(cancel, "停止", 70);
            Configure(open, "打开结果", 100);
            start.Enabled = false;
            cancel.Enabled = false;
            open.Enabled = false;
            bottom.Controls.Add(progress, 0, 0);
            bottom.Controls.Add(start, 1, 0);
            bottom.Controls.Add(cancel, 2, 0);
            bottom.Controls.Add(open, 3, 0);
            layout.Controls.Add(bottom, 0, 6);

            foreach (Control control in new Control[] { this, grid, hint })
            {
                control.DragEnter += delegate(object sender, DragEventArgs e) { e.Effect = !worker.IsBusy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; };
                control.DragDrop += delegate(object sender, DragEventArgs e) { AddPaths((string[])e.Data.GetData(DataFormats.FileDrop)); };
            }
            addFiles.Click += delegate
            {
                using (var dialog = new OpenFileDialog { Title = "选择要压缩的 PNG 图片", Filter = "PNG 图片 (*.png)|*.png", Multiselect = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK) AddPaths(dialog.FileNames);
            };
            addFolder.Click += delegate
            {
                using (var dialog = new FolderBrowserDialog { Description = "选择包含 PNG 图片的文件夹", ShowNewFolderButton = false })
                    if (dialog.ShowDialog(this) == DialogResult.OK) AddPaths(new[] { dialog.SelectedPath });
            };
            clear.Click += delegate { files.Clear(); seen.Clear(); grid.Rows.Clear(); results.Clear(); failed = 0; progress.Value = 0; hint.Visible = true; start.Enabled = false; open.Enabled = false; status.Text = "请添加 PNG 图片"; };
            start.Click += delegate { StartBatch(); };
            colorSettings.Click += delegate
            {
                using (var dialog = new ColorSettingsDialog(colorLimit))
                    if (dialog.ShowDialog(this) == DialogResult.OK && colorLimit != dialog.ColorLimit)
                    {
                        colorLimit = dialog.ColorLimit;
                        ResetBatchResults();
                        RefreshOutputNote();
                        status.Text = files.Count > 0 ? "颜色设置已更新，点击开始压缩以输出" : "请添加 PNG 图片";
                    }
            };
            sizeSettings.Click += delegate
            {
                Size? sample = null;
                if (files.Count > 0)
                {
                    try { sample = Engine.ReadSize(files[0]); }
                    catch (IOException) { }
                    catch (InvalidDataException) { }
                    catch (UnauthorizedAccessException) { }
                }
                using (var dialog = new SizeSettingsDialog(resizeOptions, sample))
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                    {
                        resizeOptions = dialog.Options.Clone();
                        ResetBatchResults();
                        status.Text = files.Count > 0 ? "尺寸设置已更新，点击开始压缩以输出" : "请添加 PNG 图片";
                        RefreshOutputNote();
                        UpdateQueueSizes();
                    }
            };
            cancel.Click += delegate { worker.CancelAsync(); cancel.Enabled = false; status.Text = "完成当前图片后停止…"; };
            open.Click += delegate { OpenResults(); };
            worker.WorkerReportsProgress = true;
            worker.WorkerSupportsCancellation = true;
            worker.DoWork += Work;
            worker.ProgressChanged += UpdateProgress;
            worker.RunWorkerCompleted += Finished;
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (!worker.IsBusy) return;
                e.Cancel = true;
                closing = true;
                worker.CancelAsync();
                status.Text = "完成当前图片后关闭…";
            };
            AddPaths(paths);
        }

        static void Configure(Button button, string text, int width)
        {
            button.Text = text;
            button.Size = new Size(width, 34);
            button.Margin = new Padding(0, 0, 8, 0);
        }

        void RefreshOutputNote()
        {
            outputNote.Text = resizeOptions.Summary + "  ·  " + ColorSettingsDialog.Summary(colorLimit) + "  ·  另存到原图旁的「PNG压缩」文件夹，同名自动编号";
        }

        void ResetBatchResults()
        {
            results.Clear();
            failed = 0;
            open.Enabled = false;
            progress.Value = 0;
            foreach (DataGridViewRow row in grid.Rows)
            {
                row.Cells["after"].Value = "—";
                row.Cells["state"].Value = "等待处理";
                row.Cells["state"].ToolTipText = "";
                row.DefaultCellStyle.ForeColor = Color.Empty;
            }
        }

        void UpdateQueueSizes()
        {
            for (int i = 0; i < files.Count; i++)
                try
                {
                    Size target = resizeOptions.TargetSize(Engine.ReadSize(files[i]));
                    grid.Rows[i].Cells["dimensions"].Value = target.Width + " × " + target.Height;
                }
                catch (IOException) { grid.Rows[i].Cells["dimensions"].Value = "—"; }
                catch (InvalidDataException) { grid.Rows[i].Cells["dimensions"].Value = "无效 PNG"; }
                catch (UnauthorizedAccessException) { grid.Rows[i].Cells["dimensions"].Value = "—"; }
                catch (ArgumentException) { grid.Rows[i].Cells["dimensions"].Value = "超出范围"; }
        }

        void Scan(string directory, List<string> discovered)
        {
            try
            {
                discovered.AddRange(Directory.GetFiles(directory, "*.png"));
                if (!recursive.Checked) return;
                foreach (string child in Directory.GetDirectories(directory))
                    if (!String.Equals(Path.GetFileName(child), "PNG压缩", StringComparison.OrdinalIgnoreCase) &&
                        (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                        Scan(child, discovered);
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        internal void AddPaths(IEnumerable<string> paths)
        {
            if (worker.IsBusy) return;
            var discovered = new List<string>();
            foreach (string path in paths)
            {
                if (Directory.Exists(path)) Scan(path, discovered);
                else if (File.Exists(path) && String.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase)) discovered.Add(path);
            }
            foreach (string path in discovered.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string full = Path.GetFullPath(path);
                if (!seen.Add(full)) continue;
                long length;
                try { length = new FileInfo(full).Length; }
                catch (IOException) { seen.Remove(full); continue; }
                catch (UnauthorizedAccessException) { seen.Remove(full); continue; }
                files.Add(full);
                int row = grid.Rows.Add(Path.GetFileName(full), Engine.Bytes(length), "—", "—", "等待处理");
                grid.Rows[row].Cells[0].ToolTipText = full;
            }
            start.Enabled = files.Count > 0;
            UpdateQueueSizes();
            status.Text = files.Count == 0 ? "请添加 PNG 图片" : "已添加 " + files.Count + " 张图片";
        }

        void StartBatch()
        {
            bool needsDownload = ToolSetup.NeedsDownload(colorLimit > 0);
            ResetBatchResults();
            addFiles.Enabled = addFolder.Enabled = clear.Enabled = recursive.Enabled = colorSettings.Enabled = sizeSettings.Enabled = start.Enabled = false;
            cancel.Enabled = true;
            if (needsDownload) status.Text = "首次使用，正在下载压缩组件…";
            worker.RunWorkerAsync(new BatchRequest { Paths = files.ToArray(), Options = resizeOptions.Clone(), ColorLimit = colorLimit });
        }

        void Work(object sender, DoWorkEventArgs e)
        {
            BatchRequest request = (BatchRequest)e.Argument;
            ToolSetup.Prepare(request.ColorLimit > 0);
            string[] batch = request.Paths;
            for (int i = 0; i < batch.Length; i++)
            {
                if (worker.CancellationPending) { e.Cancel = true; break; }
                worker.ReportProgress(i * 100 / batch.Length, new object[] { i, null });
                Result result;
                try { result = Engine.Compress(batch[i], request.Options, request.ColorLimit); }
                catch (Exception error) { result = new Result { Source = batch[i], Error = error.Message }; }
                worker.ReportProgress((i + 1) * 100 / batch.Length, new object[] { i, result });
            }
        }

        void UpdateProgress(object sender, ProgressChangedEventArgs e)
        {
            object[] update = (object[])e.UserState;
            int index = (int)update[0];
            Result result = (Result)update[1];
            progress.Value = e.ProgressPercentage;
            if (result == null)
            {
                grid.Rows[index].Cells["state"].Value = "正在处理…";
                status.Text = "正在处理 " + (index + 1) + "/" + files.Count + "：" + Path.GetFileName(files[index]);
                return;
            }
            if (result.Error != null)
            {
                failed++;
                grid.Rows[index].Cells["state"].Value = "失败（悬停查看）";
                grid.Rows[index].Cells["state"].ToolTipText = result.Error;
                grid.Rows[index].DefaultCellStyle.ForeColor = Color.Firebrick;
            }
            else
            {
                results.Add(result);
                grid.Rows[index].Cells[2].Value = Engine.Bytes(result.After);
                grid.Rows[index].Cells["dimensions"].Value = result.Width + " × " + result.Height;
                double change = result.Before > 0 ? 100.0 * ((double)result.After / result.Before - 1) : 0;
                grid.Rows[index].Cells["state"].Value = change < 0 ? "减少 " + (-change).ToString("0.0") + "%" : (change > 0 ? "增加 " + change.ToString("0.0") + "%" : "已优化");
                grid.Rows[index].Cells["state"].ToolTipText = result.Output;
            }
        }

        void Finished(object sender, RunWorkerCompletedEventArgs e)
        {
            addFiles.Enabled = addFolder.Enabled = clear.Enabled = recursive.Enabled = colorSettings.Enabled = sizeSettings.Enabled = true;
            start.Enabled = files.Count > 0;
            cancel.Enabled = false;
            open.Enabled = results.Count > 0;
            long before = results.Sum(r => r.Before), after = results.Sum(r => r.After);
            status.Text = (e.Cancelled ? "已停止。" : "处理完成。") + "成功 " + results.Count + " 张" + (failed > 0 ? "，失败 " + failed + " 张" : "") + (before > 0 ? "；" + (after <= before ? "节省 " : "增加 ") + Engine.Bytes(Math.Abs(before - after)) + "（" + (100.0 * Math.Abs(1 - (double)after / before)).ToString("0.0") + "%）" : "");
            if (e.Error != null) status.Text = "处理未完成：" + e.Error.Message;
            if (closing) Close();
        }

        void OpenResults()
        {
            string[] folders = results.Select(r => Path.GetDirectoryName(r.Output)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (string folder in folders.Take(5)) Process.Start("explorer.exe", "\"" + folder + "\"");
        }

        internal void SavePreview(string path)
        {
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Show();
            Application.DoEvents();
            using (Bitmap bitmap = new Bitmap(Width, Height)) { DrawToBitmap(bitmap, new Rectangle(Point.Empty, Size)); bitmap.Save(path, ImageFormat.Png); }
            Close();
        }
    }

    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 2 && args[0] == "--preview-sizes")
            {
                Directory.CreateDirectory(args[1]);
                using (var main = new MainWindow(new string[0])) main.SavePreview(Path.Combine(args[1], "window-size-main.png"));
                using (var original = new SizeSettingsDialog(new ResizeOptions(), new Size(2500, 2340))) original.SavePreview(Path.Combine(args[1], "dialog-original.png"));
                using (var percent = new SizeSettingsDialog(new ResizeOptions { Mode = ResizeMode.Percent, Percent = 50M }, new Size(2500, 2340))) percent.SavePreview(Path.Combine(args[1], "dialog-percent.png"));
                using (var width = new SizeSettingsDialog(new ResizeOptions { Mode = ResizeMode.Width, Width = 1280 }, new Size(2500, 2340))) width.SavePreview(Path.Combine(args[1], "dialog-width.png"));
                using (var canvas = new SizeSettingsDialog(new ResizeOptions { Mode = ResizeMode.Canvas, CanvasWidth = 1440, CanvasHeight = 1080, CanvasBackground = CanvasBackground.White }, new Size(2000, 1625))) canvas.SavePreview(Path.Combine(args[1], "dialog-canvas.png"));
                return 0;
            }
            if (args.Length == 2 && args[0] == "--preview-colors")
            {
                Directory.CreateDirectory(args[1]);
                using (var main = new MainWindow(new string[0])) main.SavePreview(Path.Combine(args[1], "window-color-main.png"));
                using (var colors = new ColorSettingsDialog(ColorSettingsDialog.DefaultColorLimit)) colors.SavePreview(Path.Combine(args[1], "dialog-color.png"));
                return 0;
            }
            if (args.Length == 2 && args[0] == "--preview")
            {
                using (var preview = new MainWindow(new string[0])) preview.SavePreview(args[1]);
                return 0;
            }
            if (args.Length >= 3 && args[0] == "--self-test")
            {
                try
                {
                    ToolSetup.Prepare(true);
                    string root = Path.GetFullPath(args[1]);
                    string inputs = Path.Combine(root, "中文 空格 & 单引号' 输入");
                    Directory.CreateDirectory(inputs);
                    string input = Path.Combine(inputs, "验证 & 图片'.png");
                    File.Copy(args[2], input, true);
                    string originalHash = Engine.HashFile(input);
                    Result first = Engine.Compress(input);
                    string firstHash = Engine.HashFile(first.Output);
                    Result second = Engine.Compress(input);
                    if (first.Output == second.Output || firstHash != Engine.HashFile(first.Output) || originalHash != Engine.HashFile(input))
                        throw new Exception("Same-name output or original preservation failed");
                    string smallFile = Path.Combine(inputs, "调色板及半透明.png");
                    using (var small = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
                    {
                        for (int y = 0; y < small.Height; y++)
                            for (int x = 0; x < small.Width; x++)
                                small.SetPixel(x, y, x < 20 ? Color.Transparent : (x < 40 ? Color.FromArgb(128, 240, 150, 20) : Color.White));
                        small.SetResolution(144, 144);
                        small.Save(smallFile, ImageFormat.Png);
                    }
                    Result smallResult = Engine.Compress(smallFile);
                    using (var empty = new MainWindow(new string[0])) empty.SavePreview(Path.Combine(root, "window-empty.png"));
                    using (var queued = new MainWindow(new[] { input })) queued.SavePreview(Path.Combine(root, "window-queued.png"));
                    File.WriteAllText(Path.Combine(root, "self-test-result.txt"), "PASS\r\nUnicode/spaces/ampersand/apostrophe paths: PASS\r\nPixels/alpha/dimensions/color metadata: PASS\r\nPalette and partial transparency: PASS\r\nOriginal unchanged: PASS\r\nSame-name results are numbered: PASS\r\nFirst output: " + first.Output + "\r\nSecond output: " + second.Output + "\r\n", Encoding.UTF8);
                    return 0;
                }
                catch (Exception error)
                {
                    Directory.CreateDirectory(args[1]);
                    File.WriteAllText(Path.Combine(args[1], "self-test-error.txt"), error.ToString(), Encoding.UTF8);
                    return 1;
                }
            }
            if (args.Length == 1 && args[0] == "--version") return 0;
            Application.Run(new MainWindow(args));
            return 0;
        }
    }
}
