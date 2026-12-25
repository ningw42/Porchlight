using namespace System.Windows.Automation

# The numeral is visible text, but not a second action or announcement in the control view.
function DeckNumeral($button) { [TreeWalker]::RawViewWalker.GetFirstChild($button) }

function CheckDeck($button, $scope, $count, $height = 30) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $digits = "$count".Length
    $width = if ($digits -le 2) { 16 } elseif ($digits -eq 3) { 22 } else { 28 }
    [void](WaitForWithDetail "$scope deck showing $count" {
        param($capture)
        $info = $button.Current
        $b = $info.BoundingRectangle
        $text = DeckNumeral $button
        $bounds = $text.Current.BoundingRectangle
        $capture.Last = "'$($info.Name)' at $b, text '$($text.Current.Name)' at $bounds"
        # UIA rounds the outer and inner edges independently, including the header's 1-DIP border.
        if ($info.Name -cne "$scope Backstage, $count" -or $info.ControlType -ne [ControlType]::Button -or
            !$info.IsKeyboardFocusable -or $info.IsOffscreen -or $text.Current.Name -cne "$count" -or $text.Current.IsControlElement -or
            [Math]::Abs($b.Height - $height * $scale) -gt 1 -or [Math]::Abs($b.Width - [Math]::Max(32, $width + 8) * $scale) -gt 1 -or
            [Math]::Abs($bounds.Width - $width * $scale) -gt 1 -or $bounds.Height -gt 14 * $scale + 1 -or
            [Math]::Abs(($bounds.Left + $bounds.Right - $b.Left - $b.Right) / 2 - $scale) -gt 2 -or
            [Math]::Abs(($bounds.Top + $bounds.Bottom - $b.Top - $b.Bottom) / 2 - $scale) -gt 2) { return }
        $range = $text.GetCurrentPattern([TextPattern]::Pattern).DocumentRange
        if ($range.GetAttributeValue([TextPattern]::FontSizeAttribute) -ne 10 -or
            $range.GetAttributeValue([TextPattern]::FontWeightAttribute) -ne 600) { throw 'Expected 10 DIP semibold numerals' }
        # Each tabular digit must have ink inside the face, clear of both outlines.
        for ($i = 0; $i -lt $digits; ++$i) {
            $x = ($bounds.Left + $bounds.Right) / 2 + ($i - ($digits - 1) / 2) * 5.6 * $scale
            $y = ($bounds.Top + $bounds.Bottom) / 2
            $sample = MeasureThemeRegion $hwnd (NewScreenRect ($x - 2 * $scale) ($y - 4 * $scale) (4 * $scale) (8 * $scale))
            if (!$sample.Owned -or $sample.Max - $sample.Min -lt 50) { $capture.Last += ", missing digit $i $($sample.Reason)"; return }
        }
        $true
    })
}

function CheckDeckFan($button, [bool]$active) {
    Add-Type -AssemblyName PresentationFramework
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $fanned = $active -and [Windows.SystemParameters]::ClientAreaAnimation
    # The rear window's raised right edge enters this strip. The focus ring and resting art do not.
    [void](WaitForWithDetail "$($button.Current.Name) fanned = $fanned" {
        param($capture)
        $face = (DeckNumeral $button).Current.BoundingRectangle
        $x = ($face.Left + $face.Right) / 2
        $y = ($face.Top + $face.Bottom) / 2
        $top = [Math]::Round($y - 12.5 * $scale)
        $sample = MeasureThemeRegion $hwnd (NewScreenRect ($x - $scale) $top (4 * $scale) ([Math]::Floor($y - 9 * $scale) - $top))
        $capture.Last = "contrast $($sample.Max - $sample.Min) in $($sample.Rect) $($sample.Reason)"
        $sample.Owned -and (($sample.Max - $sample.Min -gt 24) -eq $fanned)
    })
}
