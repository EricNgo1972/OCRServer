FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 8080

# Tesseract CLI, Poppler (pdftoppm, pdftotext, pdfinfo, pdfunite), libatomic for OpenCV's native runtime.
# Language data (eng, fra, vie) is bundled with the app in ./tessdata.
RUN apt-get update && \
    apt-get install -y --no-install-recommends \
        tesseract-ocr \
        poppler-utils \
        libatomic1 \
    && rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["OCRServer.csproj", "./"]
RUN dotnet restore "OCRServer.csproj" -r linux-x64
COPY . .
RUN dotnet publish "OCRServer.csproj" -c Release -r linux-x64 --self-contained false --no-restore -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "OCRServer.dll"]
