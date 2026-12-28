using namespace System.Windows.Automation

. "$PSScriptRoot/ThemePixels.ps1"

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

function PickerFrame($field) {
    $element = [TreeWalker]::RawViewWalker.GetParent($field)
    while ($element -and $element.Current.ProcessId -eq $viewer.Id) {
        if ($element.Current.ClassName -eq 'Flyout') { return $element.Current.BoundingRectangle }
        $element = [TreeWalker]::RawViewWalker.GetParent($element)
    }
}

function CheckSearchGlyph {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    [void](WaitForWithDetail 'search glyph centered above the root icon column' {
        param($capture)
        $field = (FindId BackstageSearch).Current.BoundingRectangle
        $rect = NewScreenRect ($field.Left + 10 * $scale) (($field.Top + $field.Bottom) / 2 - 10 * $scale) (20 * $scale) (20 * $scale)
        $sample = ReadOwnedWindowPixels $hwnd $rect
        if (!$sample.Owned) { $capture.Last = $sample.Reason; return }
        $left = $rect.Width
        $right = 0
        for ($i = 0; $i -lt $sample.Pixels.Length; ++$i) {
            $x = $i % $rect.Width
            $paper = [Drawing.Color]::FromArgb($sample.Pixels[$i - $x])
            if ((RgbDelta $paper ([Drawing.Color]::FromArgb($sample.Pixels[$i]))) -gt 40) {
                $left = [Math]::Min($left, $x)
                $right = [Math]::Max($right, $x + 1)
            }
        }
        $capture.Last = "search glyph ink from $left to $right of $($rect.Width) pixels"
        $right -gt $left -and [Math]::Abs(($left + $right - $rect.Width) / 2) -le 1
    })
}

# Check the full-row fill, rail and focus ring against nearby pixels and the row's UIA state.
function CheckPickerPaint($item, [int]$depth, [switch]$Last, [switch]$Open, [switch]$Untargeted) {
    $scale = [PorchlightChrome]::GetDpiForWindow($hwnd) / 96.0
    $targeted = !$Untargeted
    [void](WaitForWithDetail "picker row at depth $depth (open: $Open, targeted: $targeted)" {
        param($capture)
        $field = FindId BackstageSearch
        $search = $field.Current.BoundingRectangle
        $frame = PickerFrame $field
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
        $x = $search.Left + 9 * $scale
        $y = $row.Top + 8 * $scale
        $bottom = if ($Last) { $list.Bottom } else { $row.Bottom }
        $edges = @(
            (RgbDelta (Pixel $search.Left $y) (Pixel ($search.Left - 2) $y))
            (RgbDelta (Pixel ($search.Right - 1) $y) (Pixel ($search.Right + 1) $y))
            (RgbDelta (Pixel $x $row.Top) (Pixel $x ($row.Top - 2)))
            (RgbDelta (Pixel $x ($bottom - 1)) (Pixel $x ($bottom + 1)))
        )
        $capture.Last += ", painted edge deltas $edges"
        if ($item.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected -ne $targeted -or
            ($item.Current.Name -clike '*, Open in card') -ne $Open.IsPresent) { return }
        if (!$targeted) {
            # A neighboring target can touch the top or bottom but never the two side edges.
            if ($edges[0] -ge 5 -or $edges[1] -ge 5) { return }
        } elseif (($edges | Measure-Object -Minimum).Minimum -lt 5) { return }
        $marker = Pixel $search.Left $cy
        $fill = Pixel $x $cy
        $capture.Last += ", marker $marker, fill $fill"
        if ([Math]::Abs($icon.Left - $search.Left - (12 + 16 * $depth) * $scale) -gt 1 -or
            [Math]::Abs($cy - ($row.Top + $row.Bottom) / 2) -gt 1) { return }
        if ($item.Current.HasKeyboardFocus) {
            # The two-tone system focus ring must remain visible beside, not over, the rail.
            $primary = Pixel ($search.Left + 5 * $scale) $cy
            $secondary = Pixel ($search.Left + [Math]::Floor(6.5 * $scale)) $cy
            if ([Math]::Max((RgbDelta $primary $fill), (RgbDelta $secondary $fill)) -lt 20) { return }
        }
        if (!$Open) { return (RgbDelta $marker $fill) -le 8 }
        if ((RgbDelta $marker $fill) -lt 20) { return }
        $bar = 0
        while ($bar -lt 6 * $scale -and (RgbDelta $marker (Pixel ($search.Left + $bar) $cy)) -le 8) { ++$bar }
        if ([Math]::Abs($bar - 3 * $scale) -gt 0.51 -or (RgbDelta $fill (Pixel ($search.Left + $bar) $cy)) -gt 8) { return }
        foreach ($side in -1,1) {
            $mid = $search.Left + [Math]::Floor(1.5 * $scale)
            if ((RgbDelta $marker (Pixel $mid ($cy + $side * 7 * $scale))) -gt 8 -or
                (RgbDelta $fill (Pixel $mid ($cy + $side * 9 * $scale))) -gt 8) { return }
        }
        $true
    })
}

function CheckPickerBranch($parent, $child, [switch]$Last) {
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
            (RgbDelta ([Drawing.Color]::FromArgb($sample.Pixels[$offset])) (
                [Drawing.Color]::FromArgb($sample.Pixels[$offset + $x - $rect.Left]))) -gt 24
        }
        $first = [int][Math]::Floor($from.Bottom + 3 * $scale)
        $turn = [int][Math]::Floor($mid - $scale / 2)
        # A centered odd-pixel stroke can snap either way, but every slice must agree.
        $ink = @((($rect.Left + 1)..($rect.Right - 1)) | Where-Object { Stroke ($first + 2) $_ })
        $left = $ink[0]
        $width = $ink.Count
        $capture.Last = "parent $from, child $to, axis $axis, ink $ink"
        if (!$width -or [Math]::Abs($width - $scale) -gt 0.51 -or [Math]::Abs($left + $width / 2 - $axis) -gt 0.51) { return }
        if (!(Stroke $first $left)) { ++$first }
        if ([Math]::Abs($first - $from.Bottom - 3 * $scale) -gt 0.51) { return }
        # Find the snapped arm at the child's midpoint before checking both sides of the join.
        if (!(Stroke $turn ($left + $width))) { ++$turn }
        if ([Math]::Abs($turn + $width / 2 - $mid) -gt 0.51) { return }
        # Compare every scanline through the row boundary, including a continuing sibling rail.
        for ($y = $first - 1; $y -lt $turn; ++$y) {
            $capture.Last = "parent $from, child $to, axis $axis at scanline $y"
            if ((Stroke $y ($left - 1)) -or (Stroke $y ($left + $width))) { return }
            for ($x = $left; $x -lt $left + $width; ++$x) {
                if ((Stroke $y $x) -ne ($y -ge $first)) { return }
            }
        }
        $end = $to.Left - 3 * $scale
        $capture.Last += ", turn $turn to $end, stroke width $width"
        for ($y = $turn; $y -lt $turn + $width; ++$y) {
            if (Stroke $y ($left - 1)) { return }
            $x = $left
            while ($x -lt $rect.Right -and (Stroke $y $x)) { ++$x }
            if ([Math]::Abs($x - $end) -gt 0.51) { return }
        }
        for ($x = $left; $x -lt $left + $width; ++$x) {
            if ((Stroke ($turn + $width) $x) -eq $Last.IsPresent) { return }
        }
        $true
    })
}
