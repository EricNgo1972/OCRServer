# OCR Server

Production-grade OCR microservice for ERP systems. Built with .NET 10 and Tesseract OCR. Linux only.

## Design Philosophy

- **Deterministic**: Same input produces same output
- **Auditable**: Clear logging and processing metrics
- **ERP-safe**: Stateless, thread-safe, error-resilient
- **Replaceable**: Clean separation allows swapping OCR engines

## Technology Stack

- .NET 10 Web API (Linux only)
- Poppler (`pdftoppm`, `pdftotext`, `pdfinfo`, `pdfunite`) for PDFs
- OpenCvSharp (slim Linux runtime) for image preprocessing
- Tesseract 5 CLI, LSTM engine
- CPU-only, offline

## Features

- **Multilingual OCR**: Language combinations (e.g. `eng+vie`, `eng+fra`)
- **PDF support**: Uses the embedded text layer when present; otherwise renders pages with `pdftoppm` at 300 DPI
- **Preprocessing**: Grayscale → page crop (phone photos) → CLAHE → denoise → deskew → adaptive threshold → speckle removal
- **Phone photos**: converted to a document image first — page found by edge detection (brightness as fallback), background dropped, perspective flattened, resampled to 300 DPI
- **Processing profiles**: `scan` (default), `photo`, `fast`
- **Layout text**: Page text with rows and columns kept, ready for LLM extraction (invoices, forms)
- **Confidence**: Mean Tesseract word confidence, per page and overall
- **Internal security**: API key auth, per-key rate and concurrency limits, size/page validation
- **Operations dashboard**: Public `/dashboard` page with live in-memory request totals
- **Swagger UI**: Public `/swagger` page with `X-API-Key` header support for testing
- **Stateless**: No database, no session state

## API Endpoint

Public utility routes:
- `GET /` test page: describes the API and lets you upload a file to try it (enter your API key)
- `GET /health` returns `{"status":"ok"}` (provisioner health probe)
- `GET /dashboard` shows request counters
- `GET /dashboard/stats` returns the dashboard totals as JSON
- `GET /swagger` opens the Swagger UI

### POST /api/Ocr

**Headers**: `X-API-Key: <key>` (required)

**Content-Type**: `multipart/form-data`

**Form fields**:
- `file` (required): PDF or image (JPEG incl. `.jfif`, PNG, TIFF, WebP, BMP). The type is detected from the content, not the file name
- `language` (optional): Tesseract code(s), e.g. `eng`, `eng+fra`, `eng+vie`. Defaults to `eng+fra` when omitted
- `profile` (optional): Preprocessing profile — `scan` (default, scanned documents), `photo` (phone photos, uneven light), `fast` (clean inputs, minimal processing)

**Response**:
```json
{
  "engine": "tesseract-5-lstm",
  "language": "eng+vie",
  "profile": "scan",
  "confidence": 0.92,
  "pages": [
    {
      "page": 1,
      "text": "INVOICE\nSố hóa đơn: 00123\n...",
      "layoutText": "MAPLE SUPPLY INC.                    INVOICE\n...",
      "confidence": 0.92,
      "deskewAngle": -1.5
    }
  ],
  "processingMs": 640
}
```

- `text`: Tesseract's own reading order. On multi-column pages (invoices, forms) it may read column by column.
- `layoutText`: the page as printed — rows top to bottom, columns aligned with spaces, blank lines between
  sections. Invoice lines stay on one line with their quantity, price and amount. **Use this for LLM extraction.**
  Rebuilt from Tesseract word positions; for PDFs with a text layer it is `pdftotext -layout` output.

### POST /api/Ocr/pdf

Creates a searchable PDF from an uploaded PDF.

**Headers**: `X-API-Key: <key>` (required)

**Content-Type**: `multipart/form-data`

**Form fields**:
- `file` (required): PDF file
- `language` (optional): Tesseract code(s), e.g. `eng`, `eng+fra`, `eng+vie`. Defaults to `eng+fra` when omitted
- `profile` (optional): accepted for compatibility; ignored by searchable PDF generation

**Response**:
- `Content-Type: application/pdf`
- body: binary PDF stream
- filename: returned via `Content-Disposition`

## Internal Security (API Keys, Rate Limiting, Concurrency)

Request pipeline order:

**Request → API Key → Rate limit (per key) → Concurrency limit (per key) → Validation (size/pages) → OCR**

- **X-API-Key** header required. Missing → 401; Invalid → 403
- **429 Too Many Requests**: rate or concurrency limit exceeded (no queuing)
- **413 Payload Too Large**: file size or PDF page count exceeds limits

Configure in `appsettings.json` (loaded once at startup):

```json
{
  "OcrLimits": {
    "MaxUploadBytes": 20971520,
    "MaxPdfPages": 30
  },
  "ApiKeys": {
    "warehouse": {
      "Key": "a-long-random-key-for-warehouse",
      "RequestsPerMinute": 30,
      "MaxConcurrent": 2
    }
  }
}
```

**API keys.** No key ships with the app, and **the server refuses to start without one** (exit code 64).
- `OCR_API_KEY` environment variable: the main key (client `default`). This is what mk-provisioning sets per
  tenant. Optional limits: `OCR_API_KEY_RPM` (default 30) and `OCR_API_KEY_CONCURRENCY` (default 2).
- `ApiKeys` section: extra clients with their own limits, as above. As environment variables:
  `ApiKeys__warehouse__Key=...` (client names: letters, digits and `_` only).
- Outside Development, keys shorter than 16 characters are ignored.

Every OCR request is logged: `OCR | client=warehouse | pages=4 | size=2.3MB | ms=1820 | status=200 | ok`

## Deployment

Runs on Linux only (tested on Ubuntu 24.04 and the Docker image). On Windows, use WSL or Docker.

Required components:

- .NET 10 ASP.NET Core runtime (SDK to build)
- `poppler-utils`: `pdftoppm`, `pdftotext`, `pdfinfo`, `pdfunite`
- `tesseract-ocr`: Tesseract CLI used for OCR and searchable PDF generation
- `libatomic1`: required by the bundled OpenCV native library
- Language data: bundled in `tessdata/` (eng, fra, vie + `pdf.ttf`), copied to the output folder

Install on Ubuntu/Debian:

```bash
sudo apt-get update
sudo apt-get install -y poppler-utils tesseract-ocr libatomic1
```

Or from project root: `bash scripts/setup-wsl-deps.sh`

Build and run:

```bash
dotnet restore
dotnet build OCRServer.csproj -c Release
dotnet run --project OCRServer.csproj
```

Quick verification:

```bash
which tesseract pdftoppm pdftotext pdfinfo pdfunite
```

### WSL Development

Run from Windows: `.\scripts\run-wsl.ps1`

Run from inside WSL: `dotnet run` in the project folder.

Visual Studio: set launch profile to **WSL**, then F5.

## Configuration

`appsettings.json`:

```json
{
  "Ocr": {
    "TesseractDataPath": "/usr/share/tesseract-ocr/5/tessdata",
    "MaxParallelPages": 1,
    "PageSegMode": 3,
    "PageTimeoutSeconds": 120,
    "MaxImageSide": 4500,
    "TargetDpi": 300,
    "PageWidthInches": 8.5,
    "DebugImageDir": "",
    "DefaultLanguage": "eng"
  },
  "OcrLimits": { "MaxUploadBytes": 20971520, "MaxPdfPages": 30 },
  "ApiKeys": { ... }
}
```

- `TesseractDataPath`: used only when the bundled `tessdata/` folder is missing.
- `MaxParallelPages`: PDF pages OCR'd at the same time (Tesseract also uses several threads per page).
- `PageSegMode`: Tesseract `--psm` (3 = automatic layout, 6 = single block of text).
- `PageTimeoutSeconds`: per-page Tesseract time limit; a page over the limit fails the request.
- `MaxImageSide`: uploaded images larger than this (longest side, px) are scaled down. 4500 keeps small print
  readable on a letter page photo (~400 DPI); lower is faster, but decimal points in small print start to vanish.
- `TargetDpi`: a page found in a photo is resampled to this resolution (200 was too low for small print in tests).
- `PageWidthInches`: paper width used to work out a photo's DPI (8.5 for Letter; A4 is 8.27).
- `DebugImageDir`: when set, the exact image sent to Tesseract is saved there per page (for troubleshooting).

Use bundled tessdata by placing `.traineddata` files in the project `tessdata/` folder (copied to output).

## Example Usage

### cURL

```bash
curl -X POST http://localhost:5000/api/Ocr \
  -H "X-API-Key: your-key" \
  -F "file=@invoice.png" \
  -F "language=eng+vie" \
  -F "profile=scan"
```

### PowerShell

```powershell
$uri = "http://localhost:5000/api/Ocr"
$form = @{
    file = Get-Item "invoice.png"
    language = "eng+vie"
    profile = "scan"
}
$headers = @{ "X-API-Key" = "your-key" }
Invoke-RestMethod -Uri $uri -Method Post -Form $form -Headers $headers
```

### Searchable PDF Download

```powershell
$uri = "http://localhost:5000/api/ocr/pdf"
$form = @{
    file = Get-Item "document.pdf"
    language = "eng"
}
$headers = @{ "X-API-Key" = "your-key" }

Invoke-WebRequest -Uri $uri -Method Post -Form $form -Headers $headers -OutFile "searchable.pdf"
```

## Docker

See `Dockerfile` (ASP.NET Core 10 runtime image, runs as the non-root `app` user, listens on port 8080).

```bash
docker build -t ocr-server .
docker run -p 8080:8080 -e OCR_API_KEY=$(openssl rand -hex 24) ocr-server
```

## Systemd Service

Example `/etc/systemd/system/ocr-server.service`:

```ini
[Unit]
Description=OCR Server
After=network.target

[Service]
Type=notify
ExecStart=/usr/bin/dotnet /opt/ocr-server/OCRServer.dll
Restart=always
RestartSec=10
SyslogIdentifier=ocr-server
User=ocr
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=ASPNETCORE_URLS=http://localhost:5000

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl enable ocr-server
sudo systemctl start ocr-server
```

## Architecture

```
/Controllers
  OcrController.cs              # POST /api/Ocr, POST /api/Ocr/pdf
/Services
  IOcrService.cs                # Service interface
  OcrService.cs                 # Pipeline: text layer / pdftoppm → preprocessing → Tesseract
  SearchablePdfServices.cs      # Searchable PDF: pdftoppm → tesseract pdf → pdfunite
  PdftoppmPdfRenderer.cs        # PDF → images (pdftoppm)
  PdfTextExtractor.cs           # Embedded text layer (pdftotext)
  PdfInfoPageCounter.cs         # PDF page count (pdfinfo)
  PdfMergeService.cs            # Merge page PDFs (pdfunite)
/Security
  ApiKeyStore.cs                # API keys loaded at startup
/Middleware
  ApiKeyAuthenticationMiddleware.cs
  OcrConcurrencyLimiterMiddleware.cs
  OcrRequestValidationMiddleware.cs
  OcrRequestAuditMiddleware.cs
  GlobalExceptionHandler.cs
/Ocr
  TesseractRunner.cs            # Tesseract CLI: text + TSV (word boxes, confidence), searchable PDF
  LayoutTextBuilder.cs          # layoutText: rows/columns rebuilt from word boxes
/Processing
  ImagePreprocessor.cs          # Grayscale, CLAHE, denoise, threshold, speckle removal
  DeskewHelper.cs               # Skew detection and correction
  PageCropper.cs                # Find, crop and flatten the page in phone photos
/Models
  OcrRequest, OcrResponse, PageResult, ProcessingProfile (+ ProfileSettings)
```

## Troubleshooting

### "pdftoppm: command not found" or "tesseract: command not found"

Install Poppler and Tesseract: `sudo apt-get install -y poppler-utils tesseract-ocr`.

### "Unable to load shared library 'OpenCvSharpExtern'"

Install `libatomic1`. Check for other missing libraries with `ldd bin/Release/net10.0/linux-x64/libOpenCvSharpExtern.so | grep "not found"`.

### Tesseract / tessdata

- Set `Ocr:TesseractDataPath` in appsettings to a folder containing `.traineddata` files, or use the bundled `tessdata/` folder in the project.
- Ensure the requested language (e.g. `eng`, `fra`) has a corresponding `.traineddata` file.

### PDF processing (Linux)

- `pdftoppm` and `pdfinfo` come from **poppler-utils**. Verify: `which pdftoppm pdfinfo`.
- Ensure temp directory is writable (PDF conversion uses temp files).

## Limitations

- CPU-only (no GPU)
- Offline only (no cloud APIs)
- Stateless (no session management)

## License

Infrastructure service — no license restrictions specified.
