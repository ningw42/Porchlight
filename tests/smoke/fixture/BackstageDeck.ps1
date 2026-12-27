using namespace System.Windows.Automation

function Results($list = (FindId Results)) {
    if ($list) { $list.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty,[ControlType]::ListItem)) }
}

function PickerHeightMatches($pixels, $dips) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $textScale = (Get-ItemProperty 'HKCU:\Software\Microsoft\Accessibility' -ErrorAction SilentlyContinue).TextScaleFactor
    if ($textScale -le 100) { return [Math]::Abs($pixels - $dips * $scale) -le 1 }
    # At large text sizes two lines must grow; smaller increases can fit the existing minimum.
    if ($textScale -ge 125 -and $dips -eq 40) { return $pixels -gt $dips * $scale + 1 }
    $pixels -ge $dips * $scale - 1
}

# Sample the actual selection fill against its immediate surroundings, not a theme swatch.
function CheckPickerPaint($item, [int]$depth, [switch]$Last) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    [void](WaitForWithDetail "full picker highlight at depth $depth" {
        param($capture)
        $field = FindId BackstageSearch
        $search = $field.Current.BoundingRectangle
        $scroll = [TreeWalker]::RawViewWalker.GetParent($field)
        $frame = [TreeWalker]::RawViewWalker.GetParent($scroll).Current.BoundingRectangle
        $row = $item.Current.BoundingRectangle
        $icon = (FindId ProgramIcon $item).Current.BoundingRectangle
        $list = (FindId Results).Current.BoundingRectangle
        $padding = $(if (WindowsHighContrastEnabled) { 8 } else { 7 }) * $scale
        $capture.Last = "frame $frame, search $search, list $list, row $row, icon $icon"
        if ($row.IsEmpty -or [Math]::Abs($search.Top - $frame.Top - $padding) -gt 1 -or
            [Math]::Abs($list.Bottom - $frame.Bottom + $padding) -gt 1 -or
            [Math]::Abs($row.Left - $search.Left) -gt 1 -or [Math]::Abs($row.Right - $search.Right) -gt 1 -or
            ($Last -and [Math]::Abs($row.Bottom - $list.Bottom) -gt 1)) { return }
        $labels = $item.FindAll('Descendants', [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text))
        foreach ($label in $labels) {
            $bounds = $label.Current.BoundingRectangle
            if (!$bounds.IsEmpty -and ([Math]::Abs($bounds.Left - $icon.Right - 8 * $scale) -gt 1 -or
                ($labels.Count -eq 1 -and [Math]::Abs(($bounds.Top + $bounds.Bottom - $row.Top - $row.Bottom) / 2) -gt 1))) { return }
        }
        $rect = NewScreenRect ($row.Left - 3 * $scale) ($row.Top - 3 * $scale) ($row.Width + 6 * $scale) ($row.Height + 6 * $scale)
        $sample = ReadOwnedWindowPixels $hwnd $rect
        if (!$sample.Owned) { $capture.Last = $sample.Reason; return }
        function Pixel($x, $y) {
            [Drawing.Color]::FromArgb($sample.Pixels[([int]$y - $rect.Top) * $rect.Width + [int]$x - $rect.Left])
        }
        $cy = ($icon.Top + $icon.Bottom) / 2
        $x = $search.Left + 7 * $scale
        $y = $row.Top + 8 * $scale
        $bottom = if ($Last) { $list.Bottom } else { $row.Bottom }
        $edges = @(
            (DeckColorDelta (Pixel $search.Left $y) (Pixel ($search.Left - 2) $y))
            (DeckColorDelta (Pixel ($search.Right - 1) $y) (Pixel ($search.Right + 1) $y))
            (DeckColorDelta (Pixel $x $row.Top) (Pixel $x ($row.Top - 2)))
            (DeckColorDelta (Pixel $x ($bottom - 1)) (Pixel $x ($bottom + 1)))
        )
        $capture.Last += ", painted edge deltas $edges"
        if (($edges | Measure-Object -Minimum).Minimum -lt 5) { return }
        $marker = Pixel $search.Left $cy
        $fill = Pixel $x $cy
        if ((DeckColorDelta $marker $fill) -lt 20 -or
            (DeckColorDelta $marker (Pixel ($search.Left + [Math]::Round(3 * $scale) - 1) $cy)) -gt 8 -or
            (DeckColorDelta $fill (Pixel ($search.Left + [Math]::Round(3 * $scale)) $cy)) -gt 8) { return }
        foreach ($side in -1,1) {
            $mid = $search.Left + [Math]::Floor(1.5 * $scale)
            if ((DeckColorDelta $marker (Pixel $mid ($cy + $side * 7 * $scale))) -gt 8 -or
                (DeckColorDelta $fill (Pixel $mid ($cy + $side * 9 * $scale))) -gt 8) { return }
        }
        [Math]::Abs($icon.Left - $search.Left - (12 + 16 * $depth) * $scale) -le 1 -and
            [Math]::Abs($cy - ($row.Top + $row.Bottom) / 2) -le 1
    })
}

function CheckPickerBranch($parent, $child) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    [void](WaitForWithDetail 'one continuous centered branch into the child' {
        param($capture)
        $from = (FindId ProgramIcon $parent).Current.BoundingRectangle
        $to = (FindId ProgramIcon $child).Current.BoundingRectangle
        $axis = ($from.Left + $from.Right) / 2
        $mid = ($to.Top + $to.Bottom) / 2
        $rect = NewScreenRect ($axis - 3 * $scale) $from.Bottom (10 * $scale) ($mid - $from.Bottom + 3 * $scale)
        $sample = ReadOwnedWindowPixels $hwnd $rect
        if (!$sample.Owned) { $capture.Last = $sample.Reason; return }
        function Stroke($y, $x) {
            $offset = ($y - $rect.Top) * $rect.Width
            (DeckColorDelta ([Drawing.Color]::FromArgb($sample.Pixels[$offset])) (
                [Drawing.Color]::FromArgb($sample.Pixels[$offset + $x - $rect.Left]))) -gt 24
        }
        $first = [int][Math]::Round($from.Bottom + 3 * $scale)
        $turn = [int][Math]::Round($mid - $scale / 2)
        # A centered odd-pixel stroke can snap either way, but every slice must agree.
        $ink = @((($rect.Left + 1)..($rect.Right - 1)) | Where-Object { Stroke ($first + 2) $_ })
        $left = $ink[0]
        $width = $ink.Count
        $capture.Last = "parent $from, child $to, axis $axis, ink $ink"
        if (!$width -or [Math]::Abs($width - $scale) -gt 0.51 -or [Math]::Abs($left + $width / 2 - $axis) -gt 0.51) { return }
        # Compare every scanline through the row boundary, including a continuing sibling rail.
        for ($y = $first - 1; $y -lt $turn; ++$y) {
            $capture.Last = "parent $from, child $to, axis $axis at scanline $y"
            if ((Stroke $y ($left - 1)) -or (Stroke $y ($left + $width))) { return }
            for ($x = $left; $x -lt $left + $width; ++$x) {
                if ((Stroke $y $x) -ne ($y -ge $first)) { return }
            }
        }
        $end = [int][Math]::Round($to.Left - 3 * $scale)
        $capture.Last += ", turn $turn to $end"
        foreach ($y in $turn,($turn + 1)) {
            if ((Stroke $y ($end - 1)) -and !(Stroke $y $end)) { return $true }
        }
    })
}

# The numeral is visible text, but not a second action or announcement in the control view.
function DeckNumeral($button) { [TreeWalker]::RawViewWalker.GetFirstChild($button) }

function CheckDeck($button, $scope, $count, $height = 30) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $digits = "$count".Length
    $width = @(16, 18, 24, 30)[$digits - 1]
    $textScale = [Math]::Max(1.0, (Get-ItemProperty 'HKCU:\Software\Microsoft\Accessibility' -ErrorAction SilentlyContinue).TextScaleFactor / 100.0)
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
            [Math]::Abs($b.Height - $height * $scale) -gt 1 -or [Math]::Abs($b.Width - [Math]::Max(32 * $scale, $bounds.Width + 8 * $scale)) -gt 1 -or
            $bounds.Width -lt $width * $scale - 1 -or $bounds.Height -gt ($height - 3) * $scale -or
            ($textScale -eq 1 -and ($bounds.Width -gt $width * $scale + 1 -or $bounds.Height -gt 14 * $scale + 1)) -or
            [Math]::Abs(($bounds.Left + $bounds.Right - $b.Left - $b.Right) / 2 - 1.5 * $scale) -gt 1 -or
            ($textScale -eq 1 -and [Math]::Abs(($bounds.Top + $bounds.Bottom - $b.Top - $b.Bottom) / 2 - 1.5 * $scale) -gt 1)) { return }
        $range = $text.GetCurrentPattern([TextPattern]::Pattern).DocumentRange
        if ($range.GetAttributeValue([TextPattern]::FontSizeAttribute) -ne 11 -or
            $range.GetAttributeValue([TextPattern]::FontWeightAttribute) -ne 700) { throw 'Expected 11 DIP bold numerals' }
        # Each tabular digit must have ink inside the face, clear of both outlines.
        for ($i = 0; $i -lt $digits; ++$i) {
            $x = ($bounds.Left + $bounds.Right) / 2 + ($i - ($digits - 1) / 2) * 6.2 * $textScale * $scale
            $y = ($bounds.Top + $bounds.Bottom) / 2
            $sample = MeasureThemeRegion $hwnd (NewScreenRect ($x - 2 * $scale) ($y - 4 * $scale) (4 * $scale) (8 * $scale))
            if (!$sample.Owned -or $sample.Max - $sample.Min -lt 50) { $capture.Last += ", missing digit $i $($sample.Reason)"; return }
        }
        $true
    })
}

function DeckColorDelta([Drawing.Color]$a, [Drawing.Color]$b) {
    [Math]::Max([Math]::Abs($a.R - $b.R), [Math]::Max([Math]::Abs($a.G - $b.G), [Math]::Abs($a.B - $b.B)))
}

function CheckDeckAppearance($button, [bool]$active, $theme) {
    Add-Type -AssemblyName PresentationFramework
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $fanned = $active -and [Windows.SystemParameters]::ClientAreaAnimation
    $contrast = WindowsHighContrastEnabled
    [void](WaitForWithDetail "$($button.Current.Name) active = $active, fanned = $fanned" {
        param($capture)
        $b = $button.Current.BoundingRectangle
        $face = (DeckNumeral $button).Current.BoundingRectangle
        # Include the clear gutter just outside the target to catch a full-button patch too.
        $rect = NewScreenRect $b.Left $b.Top ($b.Width + 3 * $scale) $b.Height
        $sample = ReadOwnedWindowPixels $hwnd $rect
        if (!$sample.Owned) { $capture.Last = $sample.Reason; return }
        $cx = ($face.Left + $face.Right) / 2 - $rect.Left
        $cy = ($face.Top + $face.Bottom) / 2 - $rect.Top
        $halfWidth = $face.Width / (2 * $scale)
        $halfHeight = [Math]::Max(7.0, $face.Height / (2 * $scale))
        function Pixel([double]$dx, [double]$dy) {
            $x = [Math]::Floor($cx + $dx * $scale)
            $y = [Math]::Floor($cy + $dy * $scale)
            [Drawing.Color]::FromArgb($sample.Pixels[$y * $rect.Width + $x])
        }

        # Compare with the actual surface, including selection and hover, not a theme swatch.
        $surface = [Drawing.Color]::FromArgb($sample.Pixels[[int]($rect.Height / 2) * $rect.Width + $rect.Width - 1])
        $front = Pixel 0 (0.5 - $halfHeight)
        $rear = Pixel -4 (-$halfHeight - 2.5)
        $gap = Pixel 0 (-$halfHeight - 1)
        $inside = Pixel (1.75 - $halfWidth) 0
        $capture.Last = "surface $surface, front $front, rear $rear, inside $inside at $face"
        if ($active -and $contrast) {
            if ($rear.ToArgb() -ne [Drawing.SystemColors]::Highlight.ToArgb() -or
                $front.ToArgb() -ne [Drawing.SystemColors]::HighlightText.ToArgb()) { return }
        } elseif ((DeckColorDelta $rear $surface) -lt 24 -or (DeckColorDelta $front $surface) -lt 50) { return }
        if ((DeckColorDelta (Pixel 0 ($halfHeight - 0.5)) $front) -gt 12) { return }
        if ($theme -and !$contrast -and (($surface.GetBrightness() -gt 0.5) -ne ($theme -eq 'Light'))) { return }
        if (!$active) {
            # Two clear DIPs between the outlines on both axes. The covered right edge
            # of the rear window must also disappear inside the single-digit face.
            if (!$contrast -and (DeckColorDelta $front $surface) -le (DeckColorDelta $rear $surface)) { return }
            if ((DeckColorDelta (Pixel (-$halfWidth - 2.5) 0) $surface) -lt 24) { return }
            foreach ($point in @($inside, $gap, (Pixel (-$halfWidth - 1) 0))) {
                if ((DeckColorDelta $point $surface) -gt 5) { return }
            }
            if ($halfWidth -eq 8 -and (DeckColorDelta (Pixel 4.5 0) $surface) -gt 5) { return }
        } elseif ($contrast) {
            if ($inside.ToArgb() -ne [Drawing.SystemColors]::Highlight.ToArgb()) { return }
        } else {
            # Only the tint, never the rear fill, may show behind the number.
            if ((DeckColorDelta $gap $rear) -gt 8) { return }
            foreach ($channel in 'R','G','B') {
                $tint = 0.9 * $surface.$channel + 0.1 * $rear.$channel
                if ([Math]::Abs($inside.$channel - $tint) -gt 5) { return }
            }
        }
        if ($fanned) {
            $sin = [Math]::Sin(12 * [Math]::PI / 180)
            $cos = [Math]::Cos(12 * [Math]::PI / 180)
            # Bracket the exposed right edge above the face. A missing 1-DIP move paints the outer probe.
            $y = -$halfHeight - 1.5
            $edge = -4 + ($halfWidth + ($y + 4) * $sin) / $cos
            $inner = DeckColorDelta (Pixel ($edge - 0.5) $y) $rear
            $outer = DeckColorDelta (Pixel ($edge + 0.5) $y) $surface
            $capture.Last += ", right edge deltas $inner/$outer"
            if ([Math]::Max($inner, $outer) -gt (DeckColorDelta $rear $surface) / 2) { return }

            # Rotate the center of the 2-DIP corner arc, then step up one radius to its highest point.
            $tipX = -4 + ($halfWidth - 2) * $cos - ($halfHeight - 2) * $sin
            $tipY = -4 - ($halfWidth - 2) * $sin - ($halfHeight - 2) * $cos - 2
            $clearance = $cy + $tipY * $scale
            $capture.Last += ", corner clearance $clearance px"
            if ($clearance -lt 0 -or (DeckColorDelta (Pixel $tipX ($tipY + 0.75)) $surface) -lt 24) { return }
        }
        # At (-4,-4) and -12 degrees the top edge crosses this scanline near x=-2.
        $left = DeckColorDelta (Pixel -7 (-$halfHeight - 4.5)) $surface
        $right = DeckColorDelta (Pixel 0 (-$halfHeight - 4.5)) $surface
        $capture.Last += ", raised edge deltas $left/$right"
        $left -lt 24 -and (($right -gt 24) -eq $fanned)
    })
}
