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
- **PDF support**: Per page, uses the embedded text layer when present; otherwise renders the page with `pdftoppm` at 300 DPI and OCRs it (a scan with a digital cover sheet is still OCR'd)
- **Long documents**: `POST /api/Ocr/jobs` takes PDFs of hundreds of pages (default up to 2000 pages / 500 MB) and runs them in the background; poll for progress, download the result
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

Pages that already have a text layer are copied unchanged; the others get Tesseract's invisible text layer.

### Long PDFs: background jobs (`/api/Ocr/jobs`)

`POST /api/Ocr` and `POST /api/Ocr/pdf` hold the HTTP request open until OCR is done and are capped at 30 pages /
20 MB. A long scan takes minutes (roughly 2 s a page on 12 cores, see below), longer than proxies and clients
wait (Cloudflare: 100 s). Send long documents as a job instead:

| Request | Result |
|---|---|
| `POST /api/Ocr/jobs` (form: `file`, `language`, `profile`, `output` = `json` \| `pdf`) | `202` + job status. PDF only. |
| `GET /api/Ocr/jobs/{id}` | Status: `queued`, `running`, `succeeded`, `failed`, `canceled`; `pagesDone` / `pageCount` |
| `GET /api/Ocr/jobs/{id}/result` | `output=json`: same JSON as `POST /api/Ocr`. `output=pdf`: the searchable PDF (range requests supported). `409` until succeeded |
| `DELETE /api/Ocr/jobs/{id}` | Cancels the job if running and deletes it and its result. `204` |

All need `X-API-Key`; a job is only visible to the key that submitted it.

```bash
# submit
curl -s -H "X-API-Key: $KEY" -F file=@contract-400-pages.pdf -F language=eng+fra -F output=json \
  https://ocr.example.com/api/Ocr/jobs
# {"jobId":"4c52...","status":"queued","pageCount":400,"pagesDone":0,"queuePosition":1,"statusUrl":"/api/Ocr/jobs/4c52...",...}

# poll every 10-30 s until status is succeeded / failed
curl -s -H "X-API-Key: $KEY" https://ocr.example.com/api/Ocr/jobs/4c52...
# {"status":"running","pageCount":400,"pagesDone":137,...}

# download, then delete (or let it expire after Jobs:RetentionHours)
curl -s -H "X-API-Key: $KEY" https://ocr.example.com/api/Ocr/jobs/4c52.../result -o result.json
curl -s -X DELETE -H "X-API-Key: $KEY" https://ocr.example.com/api/Ocr/jobs/4c52...
```

- **One bad page does not sink the document.** A page that fails (e.g. over `Ocr:PageTimeoutSeconds`) is listed in
  `failedPages`; in JSON it carries an `error`, in a PDF it is kept as scanned, without a text layer. The job only fails
  if every page fails.
- **Limits**: 429 when the key already has `Jobs:MaxActiveJobsPerClient` jobs waiting or running; 503 (with
  `Retry-After`) when the server has `Jobs:MaxQueuedJobs`. Submitting counts against the key's per-minute rate limit;
  polling does not.
- **Jobs live in memory**: a restart loses them (status 404; the client submits again). Results are deleted
  `Jobs:RetentionHours` after the job finishes.
- **Throughput** (measured, 12-core WSL2, 120-page image-only scan, 300 DPI): JSON 230 s, searchable PDF 246 s,
  i.e. ~2 s a page. Plan ~15-20 min for 500 pages on such a machine; scale with cores.
- **Disk**: the upload and the result, plus ~8 MB per page in progress (pages are rendered one at a time per worker,
  never the whole document). While a searchable PDF is assembled, allow ~4x the input size (measured: 700 MB peak
  for a 180 MB, 248-page PDF). Put `Jobs:Directory` (and the temp folder) on a volume with room for that.

Each page in the JSON result also has `source` (`ocr` or `text-layer`) and, if it failed, `error`.

## Internal Security (API Keys, Rate Limiting, Concurrency)

Request pipeline order:

**Request → API Key → Rate limit (per key) → Concurrency limit (per key) → Validation (size/pages) → OCR**

(For a job, the concurrency slot is held only while the upload is received.)

- **X-API-Key** header required. Missing → 401; Invalid → 403
- **429 Too Many Requests**: rate or concurrency limit exceeded (no queuing)
- **413 Payload Too Large**: file size or PDF page count exceeds limits (`MaxUploadBytes`/`MaxPdfPages`, or
  `MaxJobUploadBytes`/`MaxJobPages` for jobs)

Configure in `appsettings.json` (loaded once at startup):

```json
{
  "OcrLimits": {
    "MaxUploadBytes": 20971520,
    "MaxPdfPages": 30,
    "MaxJobUploadBytes": 524288000,
    "MaxJobPages": 2000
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
  "OcrLimits": { "MaxUploadBytes": 20971520, "MaxPdfPages": 30, "MaxJobUploadBytes": 524288000, "MaxJobPages": 2000 },
  "Jobs": {
    "Directory": "",
    "MaxConcurrentJobs": 1,
    "ParallelPages": 0,
    "MaxQueuedJobs": 20,
    "MaxActiveJobsPerClient": 5,
    "RetentionHours": 24
  },
  "ApiKeys": { ... }
}
```

- `TesseractDataPath`: used only when the bundled `tessdata/` folder is missing.
- `MaxParallelPages`: PDF pages OCR'd at the same time by `/api/Ocr` and `/api/Ocr/pdf` (Tesseract also uses
  several threads per page; above 1, each Tesseract is limited to one thread, which is faster overall).
- `PageSegMode`: Tesseract `--psm` (3 = automatic layout, 6 = single block of text).
- `PageTimeoutSeconds`: per-page Tesseract time limit; a page over the limit is reported as failed (`error` on the
  page); the request fails only if every page does.
- `MaxImageSide`: uploaded images larger than this (longest side, px) are scaled down. 4500 keeps small print
  readable on a letter page photo (~400 DPI); lower is faster, but decimal points in small print start to vanish.
- `TargetDpi`: a page found in a photo is resampled to this resolution (200 was too low for small print in tests).
- `PageWidthInches`: paper width used to work out a photo's DPI (8.5 for Letter; A4 is 8.27).
- `DebugImageDir`: when set, the exact image sent to Tesseract is saved there per page (for troubleshooting).

`OcrLimits`: `MaxUploadBytes`/`MaxPdfPages` for the direct endpoints, `MaxJobUploadBytes`/`MaxJobPages` for jobs.
The server's request body limit is raised to the larger of the two, so a 500 MB upload is not cut off by Kestrel.

`Jobs` (background jobs, `/api/Ocr/jobs`):
- `Directory`: where uploads and results are kept (default: `ocrserver-jobs` under the temp folder; emptied at startup).
- `MaxConcurrentJobs`: jobs running at once. Keep 1 unless the machine has many cores: each job already uses `ParallelPages` cores.
- `ParallelPages`: pages of one job processed at once; 0 = CPU count − 1 (one core left for direct requests).
- `MaxQueuedJobs`, `MaxActiveJobsPerClient`: admission limits (503 / 429).
- `RetentionHours`: finished jobs and results are deleted this long after they finish.

As environment variables: `Jobs__ParallelPages=6`, `OcrLimits__MaxJobPages=5000`, ...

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

For long PDFs, give jobs a volume: `-v ocr-jobs:/jobs -e Jobs__Directory=/jobs`.

**Behind a proxy**: allow uploads up to `OcrLimits:MaxJobUploadBytes` (nginx `client_max_body_size 500m;`).
Cloudflare caps request bodies at 100 MB on Free/Pro plans: a larger scan must be sent to the server directly or
split by the client.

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
  OcrJobsController.cs          # /api/Ocr/jobs: submit, status, result, delete
/Services
  IOcrService.cs                # Service interface
  OcrService.cs                 # Pipeline: text layer / pdftoppm → preprocessing → Tesseract
  SearchablePdfServices.cs      # Searchable PDF: pdftoppm → tesseract pdf → pdfunite (text pages copied via pdfseparate)
  PdftoppmPdfRenderer.cs        # PDF → page images (pdftoppm), one page per worker
  PdfTextExtractor.cs           # Embedded text layer per page (pdftotext)
  PdfInfoPageCounter.cs         # PDF page count (pdfinfo)
  PdfMergeService.cs            # Merge page PDFs (pdfunite, in batches) / split pages (pdfseparate)
  ExternalProcess.cs            # Runs the CLI tools
  Jobs/                         # OcrJob, OcrJobQueue (in memory), OcrJobWorker (background service)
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
- Direct endpoints are stateless; background jobs are kept in memory and on local disk, so they are lost on
  restart and are only visible on the instance that took them (behind a load balancer, pin job routes to one
  instance or run one instance)

## License

Infrastructure service — no license restrictions specified.
