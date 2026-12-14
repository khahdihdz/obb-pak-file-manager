# OBB/Pak File Manager

Công cụ **desktop** (Windows + Linux) quản lý file ZIP/APK/OBB và Unreal Pak, viết bằng C# .NET 8 + Avalonia UI. Chạy hoàn toàn trên máy, không tải file lên đâu cả.

## Tải về

Mỗi lần push lên nhánh `main`, GitHub Actions tự build và phát hành Release mới:

- **Windows x64:** `ObbPakManager-win-x64.zip` — giải nén rồi chạy `ObbPakManager.exe`. Bản self-contained single-file, không cần cài .NET.
- **Linux x64:** `ObbPakManager-linux-x64.tar.gz` — giải nén, cấp quyền chạy rồi mở:

  ```bash
  tar -xzf ObbPakManager-linux-x64.tar.gz
  chmod +x ObbPakManager
  ./ObbPakManager
  ```

- `SHA256SUMS.txt` trong mỗi Release chứa mã băm SHA-256 để kiểm tra file tải về.

## Tính năng

- Mở `.zip` / `.apk` / `.obb` / `.pak` (kể cả `main.obb.png` thực chất là ZIP) bằng hộp thoại hoặc kéo thả; nhận diện theo magic/footer, không theo đuôi file.
- Đọc ZIP/ZIP64 chỉ qua đuôi file + central directory, chép dữ liệu theo stream: xử lý file 1,6 GB mà không nạp cả file vào RAM, không giới hạn kích thước khi dựng lại.
- Duyệt thư mục (breadcrumb lên thư mục cha, nhấp đúp để vào), tìm kiếm mọi entry, lọc theo đuôi file, sắp xếp tên/kích thước, chọn nhiều mục, thống kê Stored/Deflate hoặc NONE/Oodle.
- Xem trước: ảnh, text/JSON/INI (tối đa 512 KB đầu), hex (4 KB đầu). Video không phát trực tiếp trong archive: nút bấm trích xuất ra thư mục tạm (hiển thị kích thước) rồi mở bằng trình phát mặc định của hệ điều hành.
- Trích xuất mục đã chọn hoặc tất cả (giữ cấu trúc thư mục), thay thế entry, thêm file, xoá, đổi tên, danh sách thay đổi + hoàn tác, **Lưu thành file mới** ghi trực tiếp ra đĩa theo stream kèm tiến trình và nút huỷ.
- Kiểm CRC32 entry đã chọn (hoặc tất cả) theo stream, gắn kết quả đúng/sai từng entry.
- Mở **Pak lồng trong OBB** trực tiếp từ slice của entry `.pak` mà không trích xuất toàn bộ OBB; duyệt/tìm kiếm entry Pak (offset, kích thước, nén, số block), trích xuất entry NONE/ZLIB/GZIP, quay lại ZIP cha.

## Giới hạn cần biết

- Entry Pak nén **Oodle** chỉ xem được metadata, không giải nén/trích xuất được (thư viện Oodle là mã native đóng).
- Đóng gói lại OBB rồi ký lại APK vẫn có thể văng khi bấm icon do kiểm tra chữ ký/PackageSeal của game — công cụ không vượt qua lớp kiểm tra này.
- ZIP mã hoá hoặc phương pháp nén lạ (BZIP2/LZMA/Zstd…) không trích xuất được; entry gốc không sửa vẫn được chép nguyên byte khi dựng lại.
- Không ghi đè trực tiếp file đang mở khi lưu; hãy lưu thành tên khác, kiểm tra xong rồi tự thay thế.
- App chưa có icon riêng (dùng icon mặc định), giao diện tối, tiếng Việt.

## Cấu trúc mã nguồn

- `src/ObbPakManager.Core/` — thư viện net8.0: parser ZIP/ZIP64 + dựng lại theo stream, parser Unreal Pak (footer/index/Full Directory Index/encoded entries), CRC32, stream con cho Pak lồng nhau.
- `src/ObbPakManager.App/` — giao diện Avalonia (Windows + Linux).
- `tests/ObbPakManager.Core.Tests/` — xUnit: round-trip ZIP thay/xoá/thêm/đổi tên, Deflate, ZIP64, Pak tổng hợp bản lưu 12; test file thật tự bỏ qua khi không đặt biến môi trường `REAL_OBB`/`REAL_PAK`.

## Build từ mã nguồn

Cần .NET SDK 8:

```bash
dotnet test tests/ObbPakManager.Core.Tests -c Release
dotnet run --project src/ObbPakManager.App -c Release

# Publish Windows x64 (single-file, self-contained)
dotnet publish src/ObbPakManager.App -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false

# Publish Linux x64
dotnet publish src/ObbPakManager.App -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false
```

Kiểm chứng với file thật (tuỳ chọn):

```bash
REAL_OBB=/đường/dẫn/main.obb.png REAL_PAK=/đường/dẫn/ShotTrick-Android_Multi.pak \
  dotnet test tests/ObbPakManager.Core.Tests -c Release
```

## GitHub Actions

`.github/workflows/build.yml`: push `main`/chạy tay → build ma trận `win-x64` (windows-latest) + `linux-x64` (ubuntu-latest), test Core một lần trên Ubuntu, đóng gói `.zip`/`.tar.gz`, rồi tự tạo GitHub Release `v1.0.<run_number>` kèm `SHA256SUMS.txt`. Pull request chỉ build + test, không phát hành.

## Giấy phép

MIT — xem [LICENSE](LICENSE).
