using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace PNGOptimizer
{
    internal static class ToolSetup
    {
        private sealed class ToolRelease
        {
            internal readonly string FileName, Version, Url, RedirectHost, ArchiveEntry, ArchiveHash, ExecutableHash;
            internal readonly int ArchiveLength, ExecutableLength;

            internal ToolRelease(string fileName, string version, string url, string redirectHost, string archiveEntry,
                int archiveLength, string archiveHash, int executableLength, string executableHash)
            {
                FileName = fileName;
                Version = version;
                Url = url;
                RedirectHost = redirectHost;
                ArchiveEntry = archiveEntry;
                ArchiveLength = archiveLength;
                ArchiveHash = archiveHash;
                ExecutableLength = executableLength;
                ExecutableHash = executableHash;
            }
        }

        private static readonly ToolRelease Oxipng = new ToolRelease(
            "oxipng.exe", "oxipng-10.2.1-x64",
            "https://github.com/oxipng/oxipng/releases/download/v10.2.1/oxipng-10.2.1-x86_64-pc-windows-msvc.zip",
            "release-assets.githubusercontent.com",
            "oxipng-10.2.1-x86_64-pc-windows-msvc/oxipng.exe",
            497302, "7E940F83EE46874B73F53031F96A15834CB70B220AF27391FB06FE7B4DD798E1",
            991744, "35AE3980AB831AF64F4AECC98F69B81BFA146FA750A61D17EBBB12520128CBC8");

        private static readonly ToolRelease Pngquant = new ToolRelease(
            "pngquant.exe", "pngquant-2.17.0-x64",
            "https://pngquant.org/pngquant-windows.zip", null, "pngquant/pngquant.exe",
            377304, "BD0257AEECCFE446A4CD764927E26F8AF6051796F28ABED104307284107B120D",
            743424, "7AADAD6A50AA5C40CFCB20F9478C92F6030360A3424BC262CE383DC1E97FB86A");

        internal static bool NeedsDownload(bool needsQuantizer)
        {
            return FindTool(Oxipng) == null || (needsQuantizer && FindTool(Pngquant) == null);
        }

        internal static void Prepare(bool needsQuantizer)
        {
            if (!Environment.Is64BitOperatingSystem)
                throw new PlatformNotSupportedException("压缩工具需要支持 x64 应用的 64 位 Windows。");

            string oxipng = FindTool(Oxipng) ?? InstallTool(Oxipng);
            string pngquant = needsQuantizer ? FindTool(Pngquant) ?? InstallTool(Pngquant) : null;
            Engine.Tool = oxipng;
            if (pngquant != null) Engine.Quantizer = pngquant;
        }

        private static string CachePath(ToolRelease release)
        {
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(localData)) return null;
            return Path.Combine(localData, "png2tiny", "tools", release.Version, release.FileName);
        }

        private static string FindTool(ToolRelease release)
        {
            string sidecar = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, release.FileName);
            if (VerifyExecutable(sidecar, release)) return sidecar;
            string cached = CachePath(release);
            return VerifyExecutable(cached, release) ? cached : null;
        }

        private static bool VerifyExecutable(string path, ToolRelease release)
        {
            if (!File.Exists(path)) return false;
            try
            {
                using (var input = new BinaryReader(File.OpenRead(path)))
                {
                    Stream file = input.BaseStream;
                    if (file.Length != release.ExecutableLength || input.ReadUInt16() != 0x5A4D) return false;

                    file.Position = 0x3C;
                    int header = input.ReadInt32();
                    if (header < 64 || header > file.Length - 6) return false;
                    file.Position = header;
                    if (input.ReadUInt32() != 0x00004550 || input.ReadUInt16() != 0x8664) return false;

                    file.Position = 0;
                    return VerifyHash(file, release.ExecutableHash);
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool VerifyHash(Stream input, string expected)
        {
            using (var sha256 = SHA256.Create())
            {
                string digest = BitConverter.ToString(sha256.ComputeHash(input)).Replace("-", String.Empty);
                return digest == expected;
            }
        }

        private static string InstallTool(ToolRelease release)
        {
            string target = CachePath(release);
            if (target == null) throw new IOException("无法找到本地应用数据目录，无法准备压缩工具。");
            string directory = Path.GetDirectoryName(target);
            string candidate = Path.Combine(directory, ".download-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                // Another running instance might have completed the download already.
                if (VerifyExecutable(target, release)) return target;
                byte[] bytes = DownloadArchive(release);
                using (var payload = new MemoryStream(bytes, false))
                using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
                {
                    ZipArchiveEntry entry = archive.GetEntry(release.ArchiveEntry);
                    if (entry == null || entry.Length != release.ExecutableLength)
                        throw new InvalidDataException(release.FileName + " 的下载包内容与预期不符。");

                    Directory.CreateDirectory(directory);
                    using (Stream source = entry.Open())
                    using (Stream destination = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        source.CopyTo(destination);
                }

                if (!VerifyExecutable(candidate, release))
                    throw new InvalidDataException(release.FileName + " 的版本或校验值不符，无法使用。");

                // The candidate and destination share a directory so publication is atomic.
                try { File.Move(candidate, target); }
                catch (IOException)
                {
                    if (VerifyExecutable(target, release)) return target;
                    try { File.Replace(candidate, target, null); }
                    catch (IOException) { if (!VerifyExecutable(target, release)) throw; }
                }
                return target;
            }
            catch (WebException error)
            {
                throw new IOException("无法从官方站点下载 " + release.FileName + "，请检查网络后重试。", error);
            }
            catch (IOException error)
            {
                throw new IOException("无法准备 " + release.FileName + "，请检查网络和本地缓存后重试。", error);
            }
            catch (UnauthorizedAccessException error)
            {
                throw new IOException("无法写入 " + release.FileName + " 的本地缓存，请检查目录权限。", error);
            }
            finally
            {
                try { File.Delete(candidate); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static byte[] DownloadArchive(ToolRelease release)
        {
            var address = new Uri(release.Url);
            string officialHost = address.Host;
            // Older .NET Framework hosts may default to TLS 1.0. Honor the OS
            // settings when system-default TLS is already enabled.
            if (ServicePointManager.SecurityProtocol != (SecurityProtocolType)0)
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;

            for (int hop = 0; hop < 5; hop++)
            {
                if (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort || address.UserInfo.Length != 0 ||
                    (address.Host != officialHost && address.Host != release.RedirectHost))
                    throw new InvalidDataException(release.FileName + " 的官方站点返回了无效的下载地址。");

                var request = (HttpWebRequest)WebRequest.Create(address);
                request.AllowAutoRedirect = false;
                request.Timeout = 15000;
                request.ReadWriteTimeout = 15000;
                request.UserAgent = "png2tiny (Windows)";
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    int status = (int)response.StatusCode;
                    if (status >= 300 && status < 400)
                    {
                        Uri next;
                        string redirect = response.Headers[HttpResponseHeader.Location];
                        if (String.IsNullOrEmpty(redirect) || !Uri.TryCreate(address, redirect, out next))
                            throw new InvalidDataException(release.FileName + " 的官方站点返回了无效的下载地址。");
                        address = next;
                        continue;
                    }

                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new WebException("Unexpected download status: " + status);
                    byte[] bytes = new byte[release.ArchiveLength];
                    using (Stream stream = response.GetResponseStream())
                    {
                        int position = 0;
                        while (position < bytes.Length)
                        {
                            int count = stream.Read(bytes, position, bytes.Length - position);
                            if (count == 0) break;
                            position += count;
                        }
                        if (position != bytes.Length || stream.ReadByte() != -1)
                            throw new InvalidDataException(release.FileName + " 的下载包大小与预期不符。");
                    }
                    using (var payload = new MemoryStream(bytes, false))
                        if (!VerifyHash(payload, release.ArchiveHash))
                            throw new InvalidDataException(release.FileName + " 的下载包校验失败。");
                    return bytes;
                }
            }

            throw new InvalidDataException(release.FileName + " 的官方下载链接重定向过多，请稍后重试。");
        }
    }
}
