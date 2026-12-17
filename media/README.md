# Repository-local media

Runtime tapes and OS images stay inside this repository. `tapes/` contains the
bundled BESM-6 tape images; `media/os-dubna/` and `media/dispak/` contain the
native OS Dubna and DISPAK images referenced by `examples/machines/*.json`.

The binary images are ignored by `.gitignore` (`*.bin`) to keep the repository
history small. Populate `media/os-dubna/` with the pristine OS Dubna images using
`tools/Use-CleanMedia.ps1 -Source <pristine-media-dir>` (or copy them manually);
DISPAK images live in `media/dispak/`. Runtime, Web sessions, logs and test
scratch directories resolve under this repository and are rejected when they
point outside it.
