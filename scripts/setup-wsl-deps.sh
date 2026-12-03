#!/usr/bin/env bash
# Run this once in WSL (Ubuntu/Debian) for OCR Server: Poppler, Tesseract, libatomic.
# Usage: from project root in WSL: bash scripts/setup-wsl-deps.sh
# Or: wsl -e bash -c "cd '/mnt/c/Business Solutions/OCR Server' && bash scripts/setup-wsl-deps.sh"

set -e
echo "Installing WSL system dependencies for OCR Server (Ubuntu/Debian)..."
if ! command -v apt-get >/dev/null 2>&1; then
  echo "This script expects apt-get (Ubuntu/Debian). For other distros, install: poppler-utils, tesseract, libatomic."
  exit 1
fi
sudo apt-get update
# poppler-utils: pdftotext (text layer), pdftoppm (PDF -> images), pdfinfo (page count), pdfunite (merge)
# tesseract-ocr: Tesseract CLI
# libatomic1: required by the bundled OpenCV native library (OpenCvSharp)
sudo apt-get install -y poppler-utils tesseract-ocr libatomic1

echo "Done. You can run the app in WSL now."
