using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Services;

namespace UnitTest
{
    [TestClass]
    public class CoreUpdateTests
    {
        [TestMethod]
        public void SelectsVerifiedWindowsPackageOnlyWhenNewer()
        {
            using var json = JsonDocument.Parse("""
                {
                    "tag_name": "v1.14.10",
                    "assets": [
                        {"name":"sing-box-1.14.10-linux-amd64.tar.gz"},
                        {
                            "name":"sing-box-1.14.10-windows-amd64.zip",
                            "browser_download_url":"https://github.com/SagerNet/sing-box/releases/download/v1.14.10/sing-box-1.14.10-windows-amd64.zip",
                            "digest":"sha256:d7511909646e200c4e37ca518755d9c111d890eb41db7314e88c92c5f8005a77"
                        }
                    ]
                }
                """);
            var release = json.RootElement;
            var update = CoreUpdates.ParseRelease("SagerNet/sing-box", "sing-box.exe", new Version(1, 14, 4), release);
            Assert.AreEqual(new Version(1, 14, 10), update.Pending?.Version);
            Assert.IsFalse(CoreUpdates.ParseRelease("SagerNet/sing-box", "sing-box.exe", new Version(1, 14, 10), release).UpdateAvailable);
        }

        [TestMethod]
        public void ExtractsCoreAndLicenseFromNestedZip()
        {
            using var stream = new MemoryStream();
            using var archive = new ZipArchive(stream, ZipArchiveMode.Update);
            foreach (var file in new[] { "sing-box/sing-box.exe", "sing-box/LICENSE", "sing-box/other.txt" })
            {
                using var writer = new StreamWriter(archive.CreateEntry(file).Open());
                writer.Write(file);
            }
            var directory = Directory.CreateTempSubdirectory("core-update-test-");
            try
            {
                CoreUpdates.ExtractCore(archive, "sing-box.exe", directory.FullName);
                Assert.AreEqual("sing-box/sing-box.exe", File.ReadAllText(Path.Combine(directory.FullName, "sing-box.exe")));
                Assert.IsTrue(File.Exists(Path.Combine(directory.FullName, "sing-box.exe.LICENSE.txt")));
                Assert.AreEqual(2, directory.GetFiles().Length);
            }
            finally { directory.Delete(recursive: true); }
        }
    }
}
