# Repository cleanup SOP

Apply this after creating a replacement Windows publish package:

1. Keep the newest verified package under `publish\<current-package>`.
2. Close any older app instance before removing its package directory.
3. Remove all older directories directly under `publish` after confirming the new package contains the executable and its complete `subject-ocr` runtime.
4. Remove generated `bin` and `obj` directories. Remove the local `.nuget\packages` cache when reclaiming disk space; `dotnet restore` can recreate it.
5. Keep source, sample PDFs, `tools`, `Template`, and `.ocr-venv`; the OCR environment is an input to the packaging script.
6. Never remove user documents or `%LOCALAPPDATA%\AcceptanceFormExtractor\records.json` as part of repository cleanup.

The current executable package is self-contained only when the full `subject-ocr` folder remains beside it.
