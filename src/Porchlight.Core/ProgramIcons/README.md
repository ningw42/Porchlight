# Updating program icons

Normal builds ship the committed font as `Assets/PorchlightProgramIcons.ttf` (family **Porchlight Program Icons**) and embed the catalog and glyph map in shell core. Only maintainers regenerating the font need Python 3.10+ with `fonttools==4.62.1`.

1. Add `svg/<key>.svg`. Follow [pi.svg](svg/pi.svg): one compound filled path on a `0 0 24 24` viewBox. Expand strokes, flatten transforms, close every contour with Z, and wind cutouts opposite to the outer contours. Check the silhouette at 14 and 16 pixels.
2. Add the lowercase program ID to [catalog.json](catalog.json). Give it a source group from [the notices](ProgramIcons-NOTICES.txt), adding credits and license text for any new source. Add any `aliases`, `darkTint` and `lightTint` (`#RRGGBB`) following the [catalog rules](../AGENTS.md#program-icons).
3. From the repository root, regenerate both files in `Generated/` with one command:

   ```powershell
   python src/Porchlight.Core/ProgramIcons/build.py
   ```

4. Run `dotnet test tests/Porchlight.Core.Tests --filter FullyQualifiedName~ProgramIcon` and commit the source and generated changes together.
