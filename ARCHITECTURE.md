# Architecture Documentation

## Design Principles

### Deterministic Processing
- Same input always produces same output
- No randomness in preprocessing pipeline
- Reproducible results for auditing

### Stateless Design
- No database dependencies
- No session state
- Each request is independent
- Horizontally scalable

### Error Resilience
- OCR failures don't crash the service
- Global exception handler catches all errors
- Meaningful error messages returned to clients
- Comprehensive logging for debugging

### Clean Separation
- Controllers: HTTP handling only
- Services: Business orchestration
- Processing: Image preprocessing algorithms
- OCR: Tesseract integration
- Models: Data contracts

## Processing Pipeline

### Image Preprocessing Flow

```
Input Image (PNG/JPG/PDF)
    ↓
[PDF] → Poppler (pdftoppm) → Page Images (PNG)
    ↓
Grayscale Conversion
    ↓
[Photo] Page detection → crop + perspective flatten
    ↓
Profile Selection:
  - scan: Full pipeline
  - photo: Enhanced contrast
  - fast: Minimal processing
    ↓
CLAHE (Contrast Limited Adaptive Histogram Equalization)
    ↓
Noise Reduction (Bilateral Filter)
    ↓
Deskew Detection & Correction
    ↓
Adaptive Threshold
    ↓
Tesseract OCR (LSTM Mode)
    ↓
Text Extraction + Confidence Score
    ↓
Layout Text (rows/columns rebuilt from word positions)
```

PDF pages with a meaningful embedded text layer skip OCR (`pdftotext`, confidence 1.0, `source: text-layer`).
The decision is per page, so a scan with a digital cover sheet still has its scanned pages OCR'd.

### Long documents

PDF pages are rendered **one page per worker** (`pdftoppm -f N -l N`), processed, and deleted. pdftoppm is
single-threaded and takes ~1 s a page at 300 DPI, so rendering a whole document up front (as before) was both the
bottleneck and ~8 MB of disk per page. Now disk use is bounded by the pages in progress, whatever the length.

A page that fails (timeout, render error) is recorded on that page and the rest continue; only a document where
every page fails is an error. Searchable PDFs keep such a page as scanned, and copy text-layer pages unchanged
(`pdfseparate`). `pdfunite` merges in batches of 200 to stay under open-file limits.

Long PDFs go through background jobs (`OcrJobsController` → `OcrJobQueue` → `OcrJobWorker`): the upload is saved to
`Jobs:Directory`, the request returns 202 at once, and `Jobs:MaxConcurrentJobs` workers process jobs with
`Jobs:ParallelPages` pages at a time (Tesseract limited to one OpenMP thread each). Jobs are in memory; their folder
holds the upload until it is processed and the result until `Jobs:RetentionHours` after completion.

### Profile Details

Threshold sizes assume ~300 DPI input (PDFs are rendered at 300 DPI).

| Step | scan (default) | photo | fast |
|---|---|---|---|
| Page crop (photos with background) | yes | yes | no |
| CLAHE | clip 2.0, 8x8 tiles | clip 3.0, 8x8 tiles | clip 2.0, 4x4 tiles |
| Noise reduction | bilateral d=9, σ=75 | bilateral d=11, σ=90 | median 3x3 |
| Deskew | yes | yes | no |
| Adaptive threshold (Gaussian) | block 31, C=15 | block 41, C=12 | block 31, C=15 |
| Speckle removal (blobs ≤ 6 px) | yes | yes | yes |

Values live in `ProfileSettings` (`Models/ProcessingProfile.cs`).

**Images** are decoded with OpenCV (type detected from content; EXIF orientation applied) and scaled so the
longest side is at most `Ocr:MaxImageSide` (4500 px, about 400 DPI for a letter page photo).

**Page crop** (`PageCropper`) turns a photo into a document image: it finds the sheet of paper, warps it to a
flat rectangle and resamples it to `Ocr:TargetDpi` (300; the page's short side is taken as `Ocr:PageWidthInches`).
Two detectors, first match wins:
1. **Edge detection** (Canny, low thresholds, dilated): the page outline. Works when paper and desk are close in
   brightness or the paper is darker than the desk.
2. **Brightness** (Otsu mask of the bright region): fallback for textured surfaces (wood, stone) where edges are
   everywhere and no clean outline stands out.

A candidate is accepted only if it looks like a sheet: 20–95% of the photo, not running off two or more sides of the
frame, four corners, filling at least 80% of its outline, and paper-shaped (long/short side 1.15–1.8: Letter, A4,
Legal). The shape check stops a table box printed on the page being taken for the page.

When no page is found, the whole image is taken as the page (a scan saved as an image, or a tightly cropped photo):
its short side is treated as the paper width and it is scaled **down** to the target DPI, never up, so receipts and
small images are not enlarged. It is skipped when there is no clear sheet:
region under 20% or over 95% of the photo, touching two or more sides of the frame (a page that already fills
the photo), not four corners, or filling under 80% of its outline.

Tested and rejected: dividing out the background brightness to remove shadows. It helped one real phone photo
slightly but amplified noise in dim areas and wrecked noisy low-light images. Giving Tesseract the grayscale
image instead of the binarised one was also worse on small print.

**Deskew** uses the projection-profile method on a ~1000 px wide copy: adaptive threshold (handles uneven
light), speck removal, then for each candidate angle (±15°, 1° steps, refined to 0.1°) the row-by-row ink
totals are computed; the angle where text rows and gaps alternate most sharply wins. Works for layouts made
of short pieces (invoice columns, labels). No correction under 0.3°, or when no angle stands out (blank
page, picture, heavy noise).

**Confidence** is the mean Tesseract word confidence (TSV output, words with conf ≥ 0) divided by 100.
The overall value is weighted by word count, so blank pages don't pull it down.

## Component Responsibilities

### OcrController
- Validates HTTP request
- Handles multipart/form-data parsing
- Returns structured JSON responses
- Error handling and status codes

### OcrService
- Orchestrates entire OCR pipeline
- Handles PDF conversion to images using Poppler (pdftoppm)
- Manages page-by-page processing
- Calculates aggregate metrics (confidence, timing)

### ImagePreprocessor
- Implements preprocessing algorithms
- Profile-based processing selection
- OpenCV operations
- Memory management (Mat disposal)

### DeskewHelper
- Skew angle detection (projection profile)
- Image rotation correction
- Handles edge cases (no lines found, small angles)

### TesseractRunner
- Runs the Tesseract CLI (`--oem 1`, LSTM) on the preprocessed PNG
- Writes plain text and TSV in one pass; TSV gives word boxes and confidences
- Per-page timeout (`Ocr:PageTimeoutSeconds`)
- Searchable PDF output for `/api/ocr/pdf`

## Thread Safety

All components are designed to be thread-safe:
- Stateless services (no shared mutable state)
- Each Tesseract run is a separate process with its own temp folder
- OpenCV Mat objects are not shared
- No static mutable state

## Memory Management

- OpenCV Mat objects are disposed explicitly
- Streams are properly closed
- Large files processed in chunks (PDF pages)

## Error Handling Strategy

1. **Validation Errors** (400 Bad Request):
   - Missing file
   - Invalid language code
   - Unsupported file type
   - File too large

2. **Processing Errors** (500 Internal Server Error):
   - Image decode failure
   - OCR engine failure
   - PDF conversion failure (pdftoppm errors)
   - Preprocessing errors

3. **Service Errors**:
   - Logged with full exception details
   - User-friendly error message returned
   - Service continues operating

## Performance Considerations

- Async/await for I/O operations
- PDF pages processed with bounded parallelism (`Ocr:MaxParallelPages`; `Jobs:ParallelPages` for jobs)
- Uploads written to disk, not held in memory; page images rendered and deleted one at a time
- Measured: 120-page image-only scan on 12 cores ≈ 230 s (~2 s/page)
- Cancellation token support
- Processing time logged per request
- No blocking operations

## Extensibility Points

### Adding New OCR Engine
1. Create new runner class implementing same interface pattern
2. Update OcrService to use new engine
3. Update response model if needed

### Adding New Preprocessing Step
1. Add method to ImagePreprocessor
2. Integrate into profile pipelines
3. Update documentation

### Adding New Profile
1. Add enum value to ProcessingProfile
2. Implement profile method in ImagePreprocessor
3. Update API documentation

## Deployment Considerations

### Linux Dependencies
- .NET 10 ASP.NET Core runtime
- Tesseract OCR 5.x CLI (`tesseract-ocr`); language data is bundled in `tessdata/`
- Poppler (`poppler-utils`: pdftoppm, pdftotext, pdfinfo, pdfunite)
- `libatomic1` (OpenCvSharp slim native runtime; ships with the app)

### Resource Requirements
- CPU: Multi-core recommended for parallel requests
- Memory: ~500MB base + ~50MB per concurrent request
- Disk: Tessdata files (~100MB per language); jobs: upload + result per job, plus ~8 MB per page in progress

### Scaling
- Stateless design allows horizontal scaling
- Load balancer can distribute requests
- No shared state requires coordination

## Monitoring Points

1. **Request Metrics**:
   - Processing time per request
   - File sizes processed
   - Page counts (PDFs)

2. **Quality Metrics**:
   - Confidence scores
   - Character counts extracted
   - Language distribution

3. **Error Metrics**:
   - Error rates by type
   - Failed OCR attempts
   - Invalid requests

4. **Resource Metrics**:
   - Memory usage
   - CPU utilization
   - Request queue depth

## Layout Text

`layoutText` is built by `LayoutTextBuilder` from Tesseract's word boxes (TSV):

1. Words are grouped into rows by vertical centre (same row if within half a line height).
2. Each word is placed at the column `(left - pageLeftMargin) / medianCharWidth`, padded with spaces.
3. A vertical gap over 1.5 line heights becomes a blank line, so title, header, lines and footer stay
   visibly separated.

Tesseract's own `text` follows its block segmentation, which on invoices often reads column by column and
separates item descriptions from their quantities and amounts. `layoutText` is the field to give an LLM.
