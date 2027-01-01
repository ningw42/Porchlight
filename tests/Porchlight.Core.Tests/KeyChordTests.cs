using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Porchlight.Core.Tests;

[TestClass]
public class KeyChordTests
{
    [TestMethod]
    [DataRow("Ctrl")]
    [DataRow("Ctrl+Shift")]
    [DataRow("Ctrl+229")]
    [DataRow("Ctrl+65")]
    [DataRow("Ctrl+VK_PROCESSKEY")]
    [DataRow("Ctrl+F25")]
    [DataRow("Ctrl+Ctrl+A")]
    [DataRow("Ctrl,Alt+A")]
    [DataRow("Ctrl+A,B")]
    [DataRow("Ctrl++A")]
    [DataRow("Ctrl +S")]
    [DataRow("Ctrl+S ")]
    [DataRow("Ctrl+S\n")]
    [DataRow("S")]
    [DataRow("Shift+S")]
    [DataRow("Tab")]
    [DataRow("Shift+Escape")]
    public void UnsafeOrUnknownChordsAreRejected(string text)
    {
        Assert.IsFalse(KeyChord.TryParse(text, out _));
        Assert.ThrowsExactly<FormatException>(() => KeyChord.Parse(text));
    }

    [TestMethod]
    [DataRow(RawKeyModifiers.LeftControl, ShortcutKey.C, "copy or interrupt")]
    [DataRow(RawKeyModifiers.RightControl | RawKeyModifiers.Shift, ShortcutKey.C, "copy")]
    [DataRow(RawKeyModifiers.LeftControl, ShortcutKey.V, "paste")]
    [DataRow(RawKeyModifiers.RightControl | RawKeyModifiers.Shift, ShortcutKey.V, "paste")]
    [DataRow(RawKeyModifiers.Win | RawKeyModifiers.Shift, ShortcutKey.E, "Windows may intercept")]
    public void WarningsDoNotBlockRecording(RawKeyModifiers modifiers, ShortcutKey key, string warning)
    {
        var press = new KeyGesture((ushort)key, modifiers, false);
        Assert.AreEqual(ShortcutCapture.Chord, press.Capture(out var chord));
        StringAssert.Contains(chord.Warning, warning);
        Assert.IsNull(KeyChord.Parse("Ctrl+Alt+C").Warning);
    }

    [TestMethod]
    public void DirectConstructionEnforcesTheSameTypingBoundary()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new KeyChord(KeyModifiers.Shift, ShortcutKey.Enter));
        Assert.ThrowsExactly<ArgumentException>(() => new KeyChord(KeyModifiers.Ctrl, (ShortcutKey)0xE5));
        Assert.ThrowsExactly<ArgumentException>(() => new KeyChord((KeyModifiers)16, ShortcutKey.F1));
    }

    [TestMethod]
    [DataRow("win+sHift+alt+ctrl+s", "Ctrl+Alt+Shift+Win+S")]
    [DataRow("alt+1", "Alt+1")]
    [DataRow("Ctrl+tab", "Ctrl+Tab")]
    [DataRow("Ctrl+OemPlus", "Ctrl+OemPlus")]
    [DataRow("f1", "F1")]
    [DataRow("Shift+f24", "Shift+F24")]
    public void ChordsRoundTripInCanonicalOrder(string input, string canonical)
    {
        var chord = KeyChord.Parse(input);
        Assert.AreEqual(canonical, chord.ToString());
        Assert.IsTrue(KeyChord.TryParse(canonical, out var parsed));
        Assert.AreEqual(chord, parsed);
    }
}
