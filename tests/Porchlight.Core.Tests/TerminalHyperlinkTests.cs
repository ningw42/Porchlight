using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class TerminalHyperlinkTests
{
    [TestMethod]
    [DataRow("file:///C:/", @"C:\")]
    [DataRow("file:///C:/tools/editor.exe", @"C:\tools\editor.exe")]
    [DataRow("file://wsl$/Ubuntu", @"\\wsl$\Ubuntu")]
    [DataRow("file:///C:/.../name.%20/test.txt", @"C:\...\name. \test.txt")]
    [DataRow("FiLe://LOCALHOST/d:/one/../two%20words/%E6%B0%B4%23.txt?q=no#no", @"d:\two words\水#.txt")]
    [DataRow("file://wsl.localhost/Debian/home/a+b#fragment?ignored", @"\\wsl.localhost\Debian\home\a+b")]
    [DataRow("file://WSL$/Ubuntu/a%2520b", @"\\wsl$\Ubuntu\a%20b")]
    [DataRow("file://wsl.localhost/Debian/../../a/./b/../x~1", @"\\wsl.localhost\Debian\a\x~1")]
    public void OnlyTheOwningLocalPaneCanOpenWindowsPaths(string raw, string path)
    {
        var target = TerminalHyperlink.Resolve(raw, true);
        Assert.IsNotNull(target);
        Assert.IsTrue(target.IsFile);
        Assert.AreEqual(path, target.Destination);
        Assert.IsNull(TerminalHyperlink.Resolve(raw, false));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("  ")]
    [DataRow("some selected text")]
    [DataRow("./a.txt")]
    [DataRow("C:/a.txt")]
    [DataRow("ftp://example.test/a")]
    [DataRow("mailto:a@example.test")]
    [DataRow("vscode://file/C:/a")]
    [DataRow("https://")]
    [DataRow("http:example.test")]
    [DataRow("https://example.test/\nnext")]
    [DataRow("file:///C:/ok#\0")]
    [DataRow("file://host/C:/a")]
    [DataRow("file://localhost:80/C:/a")]
    [DataRow("file://user@localhost/C:/a")]
    [DataRow("file:///home/user/a.txt")]
    [DataRow("file:///C:relative")]
    [DataRow("file:////server/share")]
    [DataRow("file://wsl.localhost/")]
    [DataRow("file://wsl$//home")]
    [DataRow("file://wsl$/../home")]
    [DataRow("file:///C:/unescaped space.txt")]
    [DataRow("file:///C:/reserved{character}.txt")]
    [DataRow("file:///C:/NUL.txt")]
    [DataRow("file:///C:/lpt1.log")]
    [DataRow("file:///C:/path%2Fseparator")]
    [DataRow("file:///C:/bad%")]
    [DataRow("file:///C:/bad%Q1")]
    [DataRow("file:///C:/bad%FF")]
    [DataRow("file:///C:/bad%C3%28")]
    [DataRow("file:///C:/bad%00")]
    [DataRow("file://localhost/C:/bad%C2%85")]
    [DataRow("file://wsl$/Debian%5Chome/data")]
    public void RefuseMalformedOrUnsupportedTargetsOnEitherMachine(string? raw)
    {
        Assert.IsNull(TerminalHyperlink.Resolve(raw, true));
        Assert.IsNull(TerminalHyperlink.Resolve(raw, false));
    }

    [TestMethod]
    public void RefuseFilePathWithAnUnpairedSurrogate() =>
        Assert.IsNull(TerminalHyperlink.Resolve("file:///C:/a\uD800", true));

    [TestMethod]
    public void MissingFileIsSilentAndExistingFilesAndFoldersReachTheShell()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = new FileInfo(Path.Combine(dir.FullName, "test file.txt"));
            var target = TerminalHyperlink.Resolve(new Uri(file.FullName).AbsoluteUri, true)!;
            List<string> opened = [];
            target.Open(opened.Add);
            Assert.IsEmpty(opened);
            File.WriteAllText(file.FullName, "");
            target.Open(opened.Add);
            TerminalHyperlink.Resolve(new Uri(dir.FullName).AbsoluteUri, true)!.Open(opened.Add);
            CollectionAssert.AreEqual(new[] { file.FullName, dir.FullName }, opened);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void ShellFailureDoesNotEscapeToTheTerminalView()
    {
        bool attempted = false;
        TerminalHyperlink.Resolve("https://example.test/", false)!.Open(_ =>
        {
            attempted = true;
            throw new System.ComponentModel.Win32Exception();
        });
        Assert.IsTrue(attempted);
    }

    [TestMethod]
    public void UnexpectedLauncherDefectsAreNotShellFailures()
    {
        var link = TerminalHyperlink.Resolve("https://example.test/", true)!;
        Assert.ThrowsExactly<InvalidOperationException>(() => link.Open(_ => throw new InvalidOperationException()));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void HttpAndHttpsOpenOnEitherMachine(bool local)
    {
        Assert.AreEqual("http://example.test/", TerminalHyperlink.Resolve("HTTP://example.test", local)?.Destination);
        Assert.AreEqual("https://example.test/a?q=1#b", TerminalHyperlink.Resolve("https://example.test/a?q=1#b", local)?.Destination);
    }
}
