# SubFloat

Phụ đề và dịch trực tiếp nhẹ RAM cho mọi âm thanh trên Windows — ưu tiên tiếng Việt, chạy ngoại tuyến mặc định.  
Lightweight real-time subtitles and translation for any audio on Windows — Vietnamese-first, offline by default.

[![CI Windows](https://github.com/hanphanr1/subfloat/actions/workflows/ci-windows.yml/badge.svg)](https://github.com/hanphanr1/subfloat/actions/workflows/ci-windows.yml)
[![CI Linux](https://github.com/hanphanr1/subfloat/actions/workflows/ci-linux.yml/badge.svg)](https://github.com/hanphanr1/subfloat/actions/workflows/ci-linux.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[Tiếng Việt](#tiếng-việt) | [English](#english)

![SubFloat live bilingual caption overlay](docs/media/demo.gif)

---

## Tiếng Việt

### SubFloat là gì?

SubFloat là ứng dụng khay hệ thống cho Windows giúp nghe âm thanh đang phát trên máy, nhận dạng giọng nói ngay trên thiết bị, dịch trực tiếp và hiển thị phụ đề song ngữ trên lớp phủ luôn nằm trên cùng, xuyên chuột phía trên trình duyệt, trình phát video, buổi phát trực tiếp hoặc cửa sổ trò chơi không viền. Ứng dụng ưu tiên tiếng Việt, chạy ngoại tuyến mặc định, không cần tài khoản hay khóa API, phát hành theo giấy phép MIT với cả bộ cài đặt và gói di động.

### Tính năng chính

- **Thu âm linh hoạt:** thu âm thanh hệ thống (WASAPI loopback, tự theo khi đổi thiết bị phát mặc định), micro và thu âm theo từng ứng dụng (Windows 10 phiên bản 2004 trở lên / Windows 11).
- **Lớp phủ phụ đề song ngữ ưu tiên tiếng Việt:** luôn nổi trên cùng, khóa xuyên chuột không cướp tiêu điểm, kéo/thay đổi kích thước/bám cạnh 8 px, ghi nhớ vị trí theo từng màn hình (Per-Monitor-V2 DPI), ba chế độ **Song ngữ (gốc + dịch)** / **Chỉ phụ đề gốc** / **Chỉ bản dịch**, tích hợp sẵn phông chữ **Be Vietnam Pro** hiển thị trọn vẹn dấu thanh tiếng Việt và hỗ trợ phông dự phòng CJK, tự động bật viền chữ khi độ đậm của nền dưới 70%.
- **Nhận dạng giọng nói ngoại tuyến:** chạy `whisper.cpp` qua `Whisper.net` với phân đoạn giọng nói liên tục, tự động hạ bậc mô hình khi CPU không theo kịp thời gian thực và hỗ trợ tăng tốc GPU Vulkan thử nghiệm (tự động quay về CPU nếu không tương thích).
- **Dịch máy ngoại tuyến nhẹ RAM:** dùng mô hình Helsinki-NLP Opus-MT qua CTranslate2 (`int8`) với cơ chế chống lặp từ; tự nạp mô hình khi bật phụ đề và giải phóng bộ nhớ khi dừng.
- **Tùy chọn dịch qua API tương thích OpenAI:** tắt mặc định; hỗ trợ máy chủ cục bộ hoặc máy chủ từ xa tương thích OpenAI, yêu cầu xác nhận một lần cho mọi máy chủ không phải `localhost`/loopback (kể cả máy trong mạng LAN), hiển thị chỉ báo rõ ràng khi văn bản rời khỏi thiết bị và mã hóa khóa API bằng Windows DPAPI.
- **Điều khiển hằng ngày tiện lợi:** giao diện Tối / Sáng / Tương phản cao, biểu tượng khay hệ thống phân biệt trạng thái theo hình dạng, phím tắt toàn cục tùy chỉnh được và lịch sử cục bộ cho phép tìm kiếm, xuất tệp `.txt`, `.srt`, `.vtt`.

### Ảnh chụp màn hình thực tế

Tất cả ảnh dưới đây được dựng bởi SubFloat trên máy chủ kiểm thử CI Windows tự động; các ảnh lớp phủ được ghép trên nền đồ họa tổng hợp (không dùng thương hiệu hay nội dung bên thứ ba).

| Lớp phủ song ngữ (nền tối) | Khả năng đọc trên nền tương phản cao |
|---|---|
| ![Lớp phủ phụ đề song ngữ trên nền tối](docs/media/overlay-dual-dark.png) | ![Lớp phủ phụ đề song ngữ trên nền phức tạp tương phản cao](docs/media/overlay-dual-busy.png) |
| **Tổng quan — Giao diện tối** *(bảng độ trễ trong ảnh là dữ liệu mẫu kiểm thử giao diện; xem số đo thực tế ở mục [Hiệu năng và bộ nhớ đã đo](#hiệu-năng-và-bộ-nhớ-đã-đo))* | **Cài đặt phụ đề — Giao diện tối** |
| ![Trang Tổng quan của SubFloat ở giao diện tối](docs/media/page-overview-dark-100.png) | ![Trang Phụ đề với khung xem trước trực tiếp ở giao diện tối](docs/media/page-captions-dark-100.png) |
| **Cài đặt phụ đề — Giao diện sáng** | **Lịch sử song ngữ & Xuất tệp** |
| ![Trang Phụ đề của SubFloat ở giao diện sáng](docs/media/page-captions-light-100.png) | ![Trang Lịch sử với tìm kiếm và xuất tệp song ngữ](docs/media/page-history-dark-100.png) |

| Cài đặt ban đầu — Chọn mô hình, dung lượng & giấy phép |
|---|
| ![Cửa sổ Cài đặt ban đầu bước 2 chọn mô hình nhận dạng giọng nói kèm dung lượng và giấy phép](docs/media/setup-step2-models.png) |

### Kiến trúc

```mermaid
flowchart LR
    capture["WASAPI Loopback / Micro / Từng ứng dụng"] --> resample["Bộ lấy mẫu lại 16 kHz Mono"]
    resample --> vad["VAD năng lượng & Phân đoạn"]
    vad --> asr["Whisper.net ASR (CPU / Vulkan)"]
    asr --> presenter["Bộ trình bày phụ đề & Lớp phủ WPF"]
    asr --> local["Opus-MT CTranslate2 int8"]
    asr -.-> remote["API tương thích OpenAI (tùy chọn)"]
    local --> presenter
    remote -.-> presenter
    presenter -.-> history["Kho lịch sử (JSONL cục bộ, tùy chọn)"]
```

### Tải xuống và cài đặt

- **Yêu cầu hệ thống:** Windows 10 (bản dựng 19041 / phiên bản 2004 trở lên để dùng tính năng thu âm theo từng ứng dụng) hoặc Windows 11, kiến trúc x64.
- **Tải bản phát hành:** tải gói dựng sẵn tại trang [GitHub Releases](https://github.com/hanphanr1/subfloat/releases) cho `v0.1.0`:
  - `SubFloat-0.1.0-win-x64-Setup.exe` (~96.4 MiB / 101,066,008 byte) — bộ cài đặt cho từng người dùng, không cần quyền quản trị viên.
  - `SubFloat-0.1.0-win-x64-Portable.zip` (~89.2 MiB / 93,555,328 byte) — gói di động giải nén là chạy.
  - `SHA256SUMS.txt` — mã băm SHA-256 để đối chiếu tính toàn vẹn tệp tải về.
- **Cảnh báo Windows SmartScreen:** bản phát hành `v0.1.0` chưa được ký số nên Windows Defender SmartScreen có thể hiển thị cảnh báo. Hãy kiểm tra mã băm SHA-256 trước khi chạy bằng PowerShell, sau đó chọn **Thông tin thêm → Vẫn chạy** (**More info → Run anyway**):
  ```powershell
  Get-FileHash .\SubFloat-0.1.0-win-x64-Setup.exe -Algorithm SHA256
  Get-Content .\SHA256SUMS.txt
  ```
- **Chế độ di động (Portable):** gói `Portable.zip` kèm sẵn tệp `portable.flag` cạnh tệp thực thi ứng dụng (`current\portable.flag`), lưu toàn bộ cài đặt, mô hình, lịch sử và nhật ký trong thư mục `current\data\` thay vì `%AppData%\SubFloat` và `%LocalAppData%\SubFloat`. Bất kỳ bản dựng nào cũng có thể chạy với tham số `--data-dir <thư-mục>` để thay đổi thư mục dữ liệu.

**Bắt đầu nhanh:**
1. Mở SubFloat và chọn ngôn ngữ giao diện (**Tiếng Việt** hoặc **English**).
2. Ở bước **Mô hình**, chọn mô hình nhận dạng giọng nói và gói dịch cần dùng, xem giấy phép rồi nhấn tải xuống (tự động kiểm tra SHA-256).
3. Nhấn bắt đầu phụ đề và phát bất kỳ video hoặc âm thanh nào trên máy.
4. Dùng biểu tượng khay hệ thống hoặc các phím tắt bên dưới để ẩn/hiện, khóa vị trí hoặc đổi chế độ hiển thị.

### Mô hình tải lần đầu và giấy phép

Các mô hình không được commit vào kho mã nguồn này hay đóng gói sẵn trong bộ cài, mà chỉ tải theo yêu cầu sau khi bạn xác nhận trong cửa sổ Cài đặt ban đầu hoặc trang **Mô hình**. Mọi tệp đều được ghim phiên bản, dung lượng và mã băm SHA-256 trong [`catalog.json`](src/SubFloat.Core/Catalog/catalog.json). Các gói dịch Opus-MT `int8` được lưu trữ tại kho [subfloat-models](https://github.com/hanphanr1/subfloat-models).

Tổng dung lượng tải mặc định lần đầu (`whisper-small-q5_1` + `opus-mt-en-vi`): **~253.9 MiB** (~266.3 MB hệ thập phân).

| Mô hình | Vai trò | Dung lượng tải | Giấy phép |
|---|---|---:|---|
| `whisper-tiny` | Nhận dạng giọng nói (nhỏ nhất / nhanh nhất) | 74.1 MiB (77.7 MB) | MIT |
| `whisper-base` | Nhận dạng giọng nói (nhẹ RAM) | 141.1 MiB (148.0 MB) | MIT |
| `whisper-small-q5_1` *(mặc định)* | Nhận dạng giọng nói (mặc định nhẹ RAM) | 181.3 MiB (190.1 MB) | MIT |
| `whisper-small-q8_0` | Nhận dạng giọng nói (lượng tử hóa cao hơn) | 252.2 MiB (264.5 MB) | MIT |
| `whisper-small` | Nhận dạng giọng nói (bản đầy đủ) | 465.0 MiB (487.6 MB) | MIT |
| `whisper-large-v3-turbo-q5` | Nhận dạng giọng nói (khuyến nghị GPU) | 547.4 MiB (574.0 MB) | MIT |
| `opus-mt-en-vi` *(mặc định)* | Dịch máy cục bộ, CTranslate2 `int8` | 72.7 MiB (76.2 MB) | Apache-2.0 |
| `opus-mt-vi-en` | Dịch máy cục bộ, CTranslate2 `int8` | 72.7 MiB (76.2 MB) | Apache-2.0 |
| `opus-mt-ja-en` | Dịch máy cục bộ, CTranslate2 `int8` | 76.4 MiB (80.1 MB) | Apache-2.0 |
| `opus-mt-ko-en` | Dịch máy cục bộ, CTranslate2 `int8` | 78.8 MiB (82.6 MB) | Apache-2.0 |
| `opus-mt-zh-en` | Dịch máy cục bộ, CTranslate2 `int8` | 78.7 MiB (82.5 MB) | CC BY 4.0 |

- Mô hình Whisper GGML (chuyển đổi bởi `whisper.cpp`): giấy phép MIT.
- Các gói Opus-MT (Language Technology Research Group, University of Helsinki), chuyển đổi sang CTranslate2 và lượng tử hóa `int8`: giấy phép Apache-2.0, riêng `opus-mt-zh-en` theo giấy phép CC BY 4.0.
- Phông chữ phụ đề tích hợp sẵn **Be Vietnam Pro**: giấy phép SIL Open Font License 1.1.

Xem toàn bộ ghi nhận nguồn và văn bản giấy phép tại [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

### Ngôn ngữ hỗ trợ

- **Giao diện ứng dụng:** Tiếng Việt (`vi`, mặc định) và Tiếng Anh (`en`), chuyển đổi ngay lập tức không cần khởi động lại.
- **Nhận dạng giọng nói & Dịch máy:** Tiếng Việt (`vi`, đích mặc định), Tiếng Anh (`en`), Tiếng Nhật (`ja`), Tiếng Hàn (`ko`) và Tiếng Trung (`zh`), hỗ trợ tự nhận diện ngôn ngữ nói (`auto`). Khi dịch cục bộ bằng Opus-MT, cặp `en <-> vi` dịch trực tiếp và `ja`/`ko`/`zh` dịch bắc cầu qua `en`.
  - *Lưu ý kiểm chứng:* Tiếng Anh (`en`) và Tiếng Việt (`vi`) được kiểm thử đầu-cuối bằng mẫu âm thanh giọng nói tổng hợp; `ja`, `ko`, `zh` hiện mới được kiểm chứng ở mức văn bản (chưa có mẫu âm thanh tổng hợp).

### Phím tắt mặc định

| Phím tắt mặc định | Chức năng |
|---|---|
| `Ctrl+Alt+C` | Hiện / ẩn lớp phủ phụ đề |
| `Ctrl+Alt+L` | Khóa / mở khóa lớp phủ (bật/tắt xuyên chuột) |
| `Ctrl+Alt+M` | Đổi chế độ phụ đề (Song ngữ / Chỉ phụ đề gốc / Chỉ bản dịch) |
| `Ctrl+Alt+P` | Tạm dừng / tiếp tục nghe trực tiếp |

Mọi phím tắt đều có thể gán lại trong **Phím tắt** (hỗ trợ phát hiện xung đột và khôi phục mặc định).

### Hiệu năng và bộ nhớ đã đo

#### 1. Độ trễ luồng và bộ nhớ hoạt động (`SubFloat.Bench` trên Linux CPU)

Đo bằng `SubFloat.Bench` trên máy chủ ảo Linux KVM (Intel Xeon Skylake, 4 luồng / 2 nhân vật lý, chỉ CPU), phát 6 mẫu giọng nói tổng hợp (tổng 53.82 giây âm thanh) ở tốc độ thời gian thực `1.00x` với tối ưu giải phóng bộ nhớ gốc sau khi dỡ mô hình:

| Cấu hình | Chữ đầu tiên p50 / p95 | Câu hoàn chỉnh -> Bản dịch p50 / p95 | RTF luồng | RSS nạp mô hình | RSS đỉnh hoạt động | RSS sau dỡ mô hình |
|---|---:|---:|---:|---:|---:|---:|
| `whisper-tiny`, chỉ phụ đề gốc | 674.3 / 758.7 ms | - | 0.754 | 132.9 MB | 204.8 MB | 71.0 MB |
| `whisper-tiny` + `opus-mt-ct2` (`en->vi`, `int8`) | 649.1 / 814.3 ms | 286.9 / 659.8 ms | 0.772 | 224.5 MB | 332.4 MB | 79.0 MB |
| `whisper-base` + `opus-mt-ct2` (`en->vi`, `int8`) | 1019.1 / 1198.1 ms | 392.5 / 777.2 ms | 0.922 | 291.7 MB | 418.6 MB | 80.9 MB |

*Lưu ý mô hình mặc định:* `whisper-small-q5_1` (mặc định) chưa được đo hiệu năng bằng `SubFloat.Bench`; hãy kỳ vọng độ trễ trên CPU cao hơn so với `whisper-base`.

#### 2. RAM và CPU lúc rảnh trên `CI Windows` (khay hệ thống, không mở cửa sổ)

Đo tự động trên GitHub Actions `windows-latest` (`CI Windows` lượt chạy `47697723378`, `Microsoft Windows Server 2025`, build `10.0.26100`, 4 vCPU, trạng thái rảnh chỉ nằm trên khay hệ thống với `0` cửa sổ hiển thị, phụ đề đang tắt và không nạp dữ liệu mô hình):

| Kịch bản (`CI Windows` `47697723378`) | Working Set | Private Memory | CPU / Kiểm tra bổ sung | Giới hạn CI |
|---|---:|---:|---|---|
| **Release tự đóng gói** (chỉ khay hệ thống, 3 giây ổn định) | 83.85 MB | 24.86 MB | `WpfUiLoaded = false`, `0` mô-đun ASR/dịch/âm thanh | `WpfUiLoaded = false`, `0` mô-đun ASR/dịch/âm thanh |
| **Debug** (chỉ khay hệ thống, 3 giây ổn định + cửa sổ 5 giây) | 84.94 MB | 25.54 MB | `0.00%` CPU, `WpfUiLoaded = false`, `0` mô-đun ASR/dịch/âm thanh | `<= 160 MB` WS, `<= 2.0%` CPU |
| Kiểm tra vòng lặp vẽ khi rảnh (2.0 giây; phụ đề song ngữ tĩnh trên lớp phủ kiểm thử, bật giảm chuyển động) | - | - | `layoutUpdates = 0`, `geometryBuildDelta = 0`, `compositionRenderingSubscribers = 0` | `0 / 0 / 0` |

> **Lưu ý trung thực:** Các giá trị `MB` ở trên là `MiB` nhị phân (`byte / 1,048,576`). Khoảng ~25 MB Private Memory là bộ nhớ do chính ứng dụng cấp phát; phần Working Set còn lại chủ yếu là các trang dùng chung của hệ điều hành Windows, WPF và .NET (trên máy chủ CI không có GPU còn nạp thêm trình dựng phần mềm WARP). Số đo trên máy tính Windows vật lý (GPU thực không dùng WARP; mục tiêu rảnh Release là ~30–60 MB), kiểm chuẩn luồng trực tiếp bản Release và độ trễ GPU Vulkan **chưa được đo trên phần cứng thực tế** (theo dõi tại [docs/MANUAL-TEST.md](docs/MANUAL-TEST.md)). Phương pháp đo, cấu hình phần cứng, phân rã mô-đun và nhật ký gốc nằm trong [docs/PERF.md](docs/PERF.md).

### Quyền riêng tư và bảo mật

- **Ngoại tuyến mặc định:** nhận dạng giọng nói và dịch Opus-MT chạy hoàn toàn trên máy bạn. SubFloat không mở bất kỳ kết nối mạng nào khi khởi động với cấu hình mặc định.
- **Không thu thập dữ liệu:** không telemetry, không phân tích hành vi, không tự động gửi báo cáo lỗi.
- **Bảo vệ khóa API:** khóa API của máy chủ tương thích OpenAI (nếu bật) được mã hóa bằng Windows DPAPI (phạm vi CurrentUser), không bao giờ lưu vào `settings.json` hay nhật ký.
- **Bảo mật nội dung phụ đề:** nội dung lời nói và bản dịch không được ghi vào tệp nhật ký hay báo cáo sự cố theo mặc định (chỉ bật thủ công khi cần gửi báo lỗi). Lịch sử chỉ lưu cục bộ trên máy (mặc định giữ 30 ngày) và có thể tắt hoặc xóa bất cứ lúc nào.

Xem chi tiết danh sách những gì có thể rời khỏi thiết bị và quy trình báo cáo lỗ hổng tại [SECURITY.md](SECURITY.md).

### Giới hạn hiện biết

1. **Nhị phân Windows chưa ký số:** bộ cài đặt `Setup.exe` và gói `Portable.zip` của `v0.1.0` chưa có chữ ký số, nên Windows Defender SmartScreen sẽ hiển thị cảnh báo.
2. **Trò chơi toàn màn hình độc quyền:** lớp phủ luôn hiển thị phía trên hoạt động với ứng dụng cửa sổ và trò chơi toàn màn hình không viền (borderless fullscreen), không hiển thị đè lên trò chơi DirectX/Vulkan toàn màn hình độc quyền (exclusive fullscreen).
3. **GPU Vulkan thử nghiệm:** tăng tốc GPU Vulkan đang ở mức thử nghiệm và phụ thuộc vào trình điều khiển card đồ họa (ứng dụng tự thăm dò trong tiến trình con và quay về CPU nếu lỗi).
4. **Chất lượng mô hình dịch cục bộ gọn nhẹ:** các mô hình Opus-MT `int8` đánh đổi một phần sắc thái tự nhiên để giữ mức RAM thấp và tốc độ dịch nhanh.
5. **Âm thanh không phải lời nói:** nhạc nền, hiệu ứng âm thanh và tạp âm lớn không được tạo phụ đề ổn định.
6. **Phạm vi kiểm chứng `ja`, `ko`, `zh`:** tiếng Nhật, tiếng Hàn và tiếng Trung hiện mới được kiểm chứng ở mức văn bản, chưa có bộ mẫu âm thanh giọng nói tổng hợp.
7. **Thu âm theo từng ứng dụng:** tính năng chọn riêng một ứng dụng yêu cầu Windows 10 phiên bản 2004 (bản dựng 19041) trở lên.
8. **Kiểm thử trên phần cứng Windows vật lý:** các hạng mục kiểm thử thực tế trong [docs/MANUAL-TEST.md](docs/MANUAL-TEST.md) (thu âm WASAPI/micro/từng ứng dụng trên thiết bị thật, kéo thả đa màn hình 150% DPI, GPU Vulkan thực tế và chạy bền 30–60 phút / 2 giờ) chưa được thực hiện trên máy tính Windows vật lý cho `v0.1.0` — bản này hiện dựa trên bằng chứng từ CI Windows tự động và bộ đo hiệu năng Linux.

### Biên dịch từ mã nguồn

**Yêu cầu:**
- .NET 10 SDK (phiên bản được ghim trong [`global.json`](global.json)).
- Tùy chọn: CMake và trình biên dịch C++ để dựng thư viện dịch cục bộ tại [`native/subfloat-ct2`](native/subfloat-ct2/CMakeLists.txt), hoặc dùng bản dựng từ quy trình `Native CT2`.
- Đóng gói Windows (`Publish`, `Pack`) cần PowerShell 7.

**Windows** (toàn bộ giải pháp bao gồm ứng dụng WPF):

```powershell
./build.ps1 -Task Build
./build.ps1 -Task Test
./build.ps1 -Task Publish
./build.ps1 -Task Pack
./build.ps1 -Task Bench
```

**Linux** (phần lõi, bộ máy xử lý, kiểm thử và đo hiệu năng qua `SubFloat.Linux.slnf`):

```bash
make build
make test
make lint
make bench
```

Hướng dẫn đóng góp chi tiết nằm tại [CONTRIBUTING.md](CONTRIBUTING.md).

### Giấy phép và ghi nhận

SubFloat được phát hành theo [Giấy phép MIT](LICENSE).

Dự án xây dựng trên nền tảng của `whisper.cpp` và `Whisper.net`, CTranslate2, Helsinki-NLP Opus-MT, WPF-UI, NAudio, H.NotifyIcon, Velopack và bộ phông chữ Be Vietnam Pro. Bộ mẫu giọng nói tổng hợp phục vụ kiểm thử sử dụng giọng dẫn xuất từ các tập dữ liệu VAIS-1000, Hi-Fi TTS và LJ Speech. Xem danh sách đầy đủ và văn bản giấy phép tại [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

---

## English

### What is SubFloat?

SubFloat is a Windows tray application that listens to any audio playing on your PC, transcribes it on-device, translates it live, and renders bilingual captions in an always-on-top, click-through overlay above any browser, video player, livestream, or borderless game window. It is Vietnamese-first, fully offline by default, requires no accounts or API keys, and ships under the MIT License as both a per-user installer and a portable zip.

### Key features

- **Flexible audio capture:** system audio (WASAPI loopback, following default-device changes), microphone, and per-application capture (Windows 10 version 2004+ / Windows 11).
- **Vietnamese-first bilingual caption overlay:** always on top, click-through lock mode without focus theft, drag/resize/8 px magnetic snap, per-monitor placement (Per-Monitor-V2 DPI), **Dual** / **Source-only** / **Translation-only** modes, bundled **Be Vietnam Pro** font with full Vietnamese tone-mark coverage and CJK fallback, and text outline forced on whenever plate opacity is below 70%.
- **Offline speech recognition:** `whisper.cpp` via `Whisper.net` with continuous streaming coverage, automatic model downgrade when CPU decode falls behind real time, and optional experimental Vulkan GPU acceleration with automatic CPU fallback.
- **RAM-light offline neural translation:** Helsinki-NLP Opus-MT models via CTranslate2 (`int8`) with repetition/degeneration guards; models load on demand when captions start and release memory when stopped.
- **Optional OpenAI-compatible remote translation:** disabled by default; supports local or remote OpenAI-compatible endpoints, requires explicit one-time consent for non-loopback hosts (LAN included), shows a persistent remote indicator while active, and encrypts API keys with Windows DPAPI.
- **Everyday controls:** Dark, Light, and High-Contrast themes, shape-differentiated tray status icons, customizable global hotkeys, and searchable local transcript history with `.txt`, `.srt`, and `.vtt` export.

### Real screenshots

All screenshots below are rendered by SubFloat on the Windows CI runner; overlay images are composited over a procedural backdrop (no third-party media or brands).

| Dual bilingual overlay (dark backdrop) | Readability over high-contrast busy backdrop |
|---|---|
| ![Dual bilingual caption overlay on dark backdrop](docs/media/overlay-dual-dark.png) | ![Dual bilingual caption overlay on busy high-contrast backdrop](docs/media/overlay-dual-busy.png) |
| **Overview — Dark theme** *(latency table numbers in this screenshot are sample UI fixture data; see [Measured performance and memory](#measured-performance-and-memory) for real measurements)* | **Captions settings & live preview — Dark theme** |
| ![SubFloat Overview page in Dark theme](docs/media/page-overview-dark-100.png) | ![SubFloat Captions page with live preview in Dark theme](docs/media/page-captions-dark-100.png) |
| **Captions settings — Light theme parity** | **Searchable bilingual history & export** |
| ![SubFloat Captions page in Light theme](docs/media/page-captions-light-100.png) | ![SubFloat History page with search and bilingual export](docs/media/page-history-dark-100.png) |

| First-run Setup — Model selector with sizes & licenses |
|---|
| ![SubFloat first-run Setup step 2 showing speech models with sizes and licenses](docs/media/setup-step2-models.png) |

### Architecture

```mermaid
flowchart LR
    capture["WASAPI Loopback / Mic / Per-App Audio"] --> resample["16 kHz Mono Resampler"]
    resample --> vad["Energy VAD & Segmenter"]
    vad --> asr["Whisper.net ASR (CPU / Vulkan)"]
    asr --> presenter["Caption Presenter & Floating WPF Overlay"]
    asr --> local["Opus-MT CTranslate2 int8"]
    asr -.-> remote["OpenAI-Compatible Remote API (optional)"]
    local --> presenter
    remote -.-> presenter
    presenter -.-> history["History Store (local JSONL, optional)"]
```

### Download and install

- **System requirements:** Windows 10 (build 19041 / version 2004 or newer for per-application capture) or Windows 11, x64.
- **Download packages:** pre-built packages are published on [GitHub Releases](https://github.com/hanphanr1/subfloat/releases) for `v0.1.0`:
  - `SubFloat-0.1.0-win-x64-Setup.exe` (~96.4 MiB / 101,066,008 bytes) — per-user installer, no administrator rights required.
  - `SubFloat-0.1.0-win-x64-Portable.zip` (~89.2 MiB / 93,555,328 bytes) — extract-and-run portable archive.
  - `SHA256SUMS.txt` — SHA-256 checksums for verifying downloaded packages.
- **Windows SmartScreen:** `v0.1.0` binaries are not code-signed, so Windows Defender SmartScreen may display a warning. Verify the SHA-256 hash in PowerShell first, then select **More info -> Run anyway**:
  ```powershell
  Get-FileHash .\SubFloat-0.1.0-win-x64-Setup.exe -Algorithm SHA256
  Get-Content .\SHA256SUMS.txt
  ```
- **Portable mode:** the portable zip includes a `portable.flag` file beside the app executable (`current\portable.flag`), keeping settings, models, history, and logs inside `current\data\` rather than `%AppData%\SubFloat` and `%LocalAppData%\SubFloat`. Any build can also be launched with `--data-dir <folder>` to override the data directory.

**Quick start:**
1. Launch SubFloat and choose your UI language (**Tiếng Việt** or **English**).
2. In **Models**, pick a speech recognition model and optional translation pack, review the licenses, and download (SHA-256 verified automatically).
3. Start captions and play any audio or video on your PC.
4. Use the system tray menu or the hotkeys below to show/hide, lock position, or cycle caption modes.

### First-run models and licenses

Model files are not committed to this repository or bundled in the installer. They are downloaded on demand after you confirm in first-run Setup or the **Models** page, with pinned revisions, byte sizes, and SHA-256 hashes in [`catalog.json`](src/SubFloat.Core/Catalog/catalog.json). Quantized Opus-MT `int8` translation packs are hosted on the [subfloat-models](https://github.com/hanphanr1/subfloat-models) mirror.

Default first-run download total (`whisper-small-q5_1` + `opus-mt-en-vi`): **~253.9 MiB** (~266.3 MB decimal).

| Model | Role | Download size | License |
|---|---|---:|---|
| `whisper-tiny` | Speech recognition (smallest / fastest) | 74.1 MiB (77.7 MB) | MIT |
| `whisper-base` | Speech recognition (low RAM) | 141.1 MiB (148.0 MB) | MIT |
| `whisper-small-q5_1` *(default)* | Speech recognition (RAM-light default) | 181.3 MiB (190.1 MB) | MIT |
| `whisper-small-q8_0` | Speech recognition (higher-precision quantized) | 252.2 MiB (264.5 MB) | MIT |
| `whisper-small` | Speech recognition (full precision) | 465.0 MiB (487.6 MB) | MIT |
| `whisper-large-v3-turbo-q5` | Speech recognition (GPU recommended) | 547.4 MiB (574.0 MB) | MIT |
| `opus-mt-en-vi` *(default)* | Local translation, CTranslate2 `int8` | 72.7 MiB (76.2 MB) | Apache-2.0 |
| `opus-mt-vi-en` | Local translation, CTranslate2 `int8` | 72.7 MiB (76.2 MB) | Apache-2.0 |
| `opus-mt-ja-en` | Local translation, CTranslate2 `int8` | 76.4 MiB (80.1 MB) | Apache-2.0 |
| `opus-mt-ko-en` | Local translation, CTranslate2 `int8` | 78.8 MiB (82.6 MB) | Apache-2.0 |
| `opus-mt-zh-en` | Local translation, CTranslate2 `int8` | 78.7 MiB (82.5 MB) | CC BY 4.0 |

- Whisper GGML models (converted by `whisper.cpp`): MIT License.
- Opus-MT packs (Language Technology Research Group, University of Helsinki), converted to CTranslate2 and quantized to `int8`: Apache-2.0, except `opus-mt-zh-en` (CC BY 4.0).
- Bundled caption font **Be Vietnam Pro**: SIL Open Font License 1.1.

Full attributions and complete license texts are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

### Languages supported

- **Application UI:** Vietnamese (`vi`, default) and English (`en`), switchable instantly without restarting.
- **Speech recognition & translation:** Vietnamese (`vi`, default target), English (`en`), Japanese (`ja`), Korean (`ko`), and Chinese (`zh`), with automatic spoken-language detection (`auto`). Local Opus-MT translates `en <-> vi` directly and pivots `ja`/`ko`/`zh` through `en`.
  - *Verification note:* English (`en`) and Vietnamese (`vi`) are verified end-to-end with synthetic speech fixtures; `ja`, `ko`, and `zh` are currently verified at the text level only (no synthetic speech audio fixtures).

### Default hotkeys

| Default hotkey | Action |
|---|---|
| `Ctrl+Alt+C` | Show / hide the caption overlay |
| `Ctrl+Alt+L` | Lock / unlock the overlay (click-through toggle) |
| `Ctrl+Alt+M` | Cycle display mode (Dual / Source / Translation) |
| `Ctrl+Alt+P` | Pause / resume live capture |

All hotkeys can be rebound on the **Hotkeys** page (with conflict detection and restore defaults).

### Measured performance and memory

#### 1. Streaming latency and active memory (`SubFloat.Bench` on Linux CPU)

Measured with `SubFloat.Bench` on a Linux KVM VPS (Intel Xeon Skylake, 4 logical / 2 physical cores, CPU only), playing 6 synthetic speech fixtures (53.82 s total audio) at `1.00x` real time with native heap release enabled:

| Configuration | First partial p50 / p95 | Final -> Translation p50 / p95 | Stream RTF | Loaded RSS | Active Peak RSS | Post-Unload RSS |
|---|---:|---:|---:|---:|---:|---:|
| `whisper-tiny`, source only | 674.3 / 758.7 ms | - | 0.754 | 132.9 MB | 204.8 MB | 71.0 MB |
| `whisper-tiny` + `opus-mt-ct2` (`en->vi`, `int8`) | 649.1 / 814.3 ms | 286.9 / 659.8 ms | 0.772 | 224.5 MB | 332.4 MB | 79.0 MB |
| `whisper-base` + `opus-mt-ct2` (`en->vi`, `int8`) | 1019.1 / 1198.1 ms | 392.5 / 777.2 ms | 0.922 | 291.7 MB | 418.6 MB | 80.9 MB |

*Default model note:* `whisper-small-q5_1` (default) has not been benchmarked yet; expect higher latency than `whisper-base` on CPU.

#### 2. Idle RAM and CPU on `CI Windows` (tray-only, no visible windows)

Measured automatically on GitHub Actions `windows-latest` (`CI Windows` run `47697723378`, `Microsoft Windows Server 2025`, build `10.0.26100`, 4 vCPU, true tray-only idle with `0` visible windows, subtitles off, and no model bytes loaded):

| Scenario (`CI Windows` `47697723378`) | Working Set | Private Memory | CPU / Additional checks | CI gate |
|---|---:|---:|---|---|
| **Release self-contained** (tray-only, 3 s settle) | 83.85 MB | 24.86 MB | `WpfUiLoaded = false`, `0` ASR/translation/audio modules | `WpfUiLoaded = false`, `0` ASR/translation/audio modules |
| **Debug** (tray-only, 3 s settle + 5 s window) | 84.94 MB | 25.54 MB | `0.00%` CPU, `WpfUiLoaded = false`, `0` ASR/translation/audio modules | `<= 160 MB` WS, `<= 2.0%` CPU |
| Idle render-loop probe (2.0 s; static bilingual caption in test overlay, reduced motion on) | - | - | `layoutUpdates = 0`, `geometryBuildDelta = 0`, `compositionRenderingSubscribers = 0` | `0 / 0 / 0` |

> **Measurement honesty note:** `MB` values above are binary `MiB` (`bytes / 1,048,576`). Roughly ~25 MB of Private Memory is app-committed memory; the remaining Working Set is mostly shared Windows, WPF, and .NET framework pages (plus WARP software rendering on headless CI runners). Physical Windows desktop idle RAM (real GPU without WARP software rendering; Release target ~30–60 MB), active streaming Release benchmarks, and Vulkan GPU latency **have not yet been measured on real hardware** (tracked in [docs/MANUAL-TEST.md](docs/MANUAL-TEST.md)). Full methodology, hardware specs, module breakdown, and verbatim benchmark outputs are recorded in [docs/PERF.md](docs/PERF.md).

### Privacy and security

- **Offline by default:** speech recognition and local Opus-MT translation run on your device. SubFloat makes zero network connections at startup with default settings.
- **No telemetry:** no analytics, no usage tracking, and no automatic crash uploads.
- **Encrypted API keys:** if you enable an OpenAI-compatible remote endpoint, your API key is encrypted with Windows DPAPI (CurrentUser scope) and is never written to `settings.json` or log files.
- **Local-only transcripts:** transcript text is excluded from logs and crash dumps by default (opt-in only for bug reports). History is stored locally on your PC (30-day retention by default) and can be disabled or deleted at any time.

See [SECURITY.md](SECURITY.md) for the complete breakdown of what can leave the device, when, and how to report vulnerabilities.

### Known limitations

1. **Unsigned Windows binaries:** `v0.1.0` installers (`Setup.exe`) and portable zips are not code-signed, so Windows Defender SmartScreen displays a warning.
2. **Exclusive fullscreen games:** the always-on-top overlay works over windowed and borderless fullscreen applications, not over exclusive fullscreen DirectX/Vulkan games.
3. **Experimental Vulkan GPU acceleration:** Vulkan GPU acceleration is experimental and depends on driver support (probed in a child process with automatic CPU fallback).
4. **Compact local translation models:** lightweight local Opus-MT `int8` models trade some phrasing nuance for low RAM footprint and fast CPU latency.
5. **Non-speech audio:** music, sound effects, and heavy background noise are not captioned reliably.
6. **Text-level verification for `ja`, `ko`, `zh`:** Japanese, Korean, and Chinese are verified at the text level only (no synthetic speech audio fixtures).
7. **Per-application audio capture OS floor:** single-application capture requires Windows 10 version 2004 (build 19041) or newer.
8. **Physical Windows hardware verification pending:** the physical Windows hardware checks in [docs/MANUAL-TEST.md](docs/MANUAL-TEST.md) (real WASAPI loopback/mic/per-app capture, multi-monitor 150% DPI drag/snap, physical Vulkan GPU, and extended 30–60 min / 2-hour stability soak) have not yet been executed on physical desktop hardware for `v0.1.0`; verification so far relies on automated Windows CI and Linux CPU benchmarks.

### Build from source

**Prerequisites:**
- .NET 10 SDK (version pinned in [`global.json`](global.json)).
- Optional: CMake and a C++ toolchain to build the local translator library in [`native/subfloat-ct2`](native/subfloat-ct2/CMakeLists.txt), or use the binary built by the `Native CT2` workflow.
- Windows packaging (`Publish`, `Pack`) requires PowerShell 7.

**Windows** (full solution, including the WPF app):

```powershell
./build.ps1 -Task Build
./build.ps1 -Task Test
./build.ps1 -Task Publish
./build.ps1 -Task Pack
./build.ps1 -Task Bench
```

**Linux** (core, engines, tests, and benchmark via `SubFloat.Linux.slnf`):

```bash
make build
make test
make lint
make bench
```

See [CONTRIBUTING.md](CONTRIBUTING.md) for full contributor guidelines.

### License and acknowledgements

SubFloat is released under the [MIT License](LICENSE).

It builds on `whisper.cpp` and `Whisper.net`, CTranslate2, Helsinki-NLP Opus-MT, WPF-UI, NAudio, H.NotifyIcon, Velopack, and the Be Vietnam Pro typeface. Synthetic test speech fixtures use voices derived from the VAIS-1000, Hi-Fi TTS, and LJ Speech datasets. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for complete attributions and license texts.
