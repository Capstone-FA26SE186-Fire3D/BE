# Thử MCP chỉ đọc trên máy cá nhân · BE #273

**Câu hỏi thử nghiệm** — Khi tổ chức A mở trường học, dịch vụ có trả đúng số tầng đã khai báo và từ chối dữ liệu của tổ chức B không?

Trường A khai báo 5 tầng, chung cư B khai báo 8 tầng. Đây là dữ liệu giả. Công cụ `building_summary` chỉ trả nguồn khai báo, mã công trình, mã phiên bản, loại, số tầng và thời điểm cập nhật. Không có số điện thoại và không kết luận về IFC hay an toàn PCCC.

## Chạy lại

Trên Windows cần .NET 10 và các lệnh PostgreSQL 17 trong PATH. Chạy từ thư mục gốc repo BE. Chọn thư mục tạm có quyền ghi.

```powershell
.\Fire3D\McpPilot\run.ps1 -Scratch D:\
```

Script tạo một cụm PostgreSQL tạm chỉ nghe tại 127.0.0.1, tạo hai tổ chức và tài khoản chỉ có quyền gọi hàm đọc. Khi chạy xong, script dừng cụm và dọn thư mục vừa tạo. Không áp dụng fixture.sql vào cơ sở dữ liệu FET3D. Dự án nằm ngoài solution API và không tự khởi động khi deploy.

## Điều chỉnh sau khi kiểm tra lại

Bản trước chạy hai tiến trình, mỗi tiến trình giữ cố định một người dùng. Do đó số đo RAM của tiến trình thứ nhất chưa đại diện cho hai tổ chức chạy chung. Bản hiện tại có một client, một kênh stdio, một tiến trình MCP và một nhóm kết nối SQL. Mỗi yêu cầu có mã cấp quyền riêng trong metadata do client thử nghiệm cấp. Mã này gắn với người dùng và yêu cầu trong bảng phạm vi. Mã công trình và phiên bản truyền qua tham số công cụ phải khớp phạm vi đó.

**Lỗi đã tái hiện hai lần** — Trong lúc yêu cầu A chờ khóa bảng, quản trị viên tắt tài khoản A rồi giải phóng khóa. Hàm SQL cũ dùng trạng thái trước lúc chờ nên vẫn trả dữ liệu. Lần chạy trước chỉ thử thu hồi quyền trước khi gửi yêu cầu.

**Cách sửa trong bộ thử** — Hàm lấy khóa đọc trước rồi mới đọc trạng thái quyền ở mức cô lập READ COMMITTED. Kiểm tra hạn theo đồng hồ lúc đọc. Nếu thiếu quyền hoặc mã cấp quyền sai, trả `AI_CONTEXT_NOT_FOUND`. Chỉ trả `AI_CONTEXT_STALE` khi đã kiểm tra quyền và thấy dữ liệu đã đổi. Quá hạn chờ khóa (1,5 giây trong bộ thử) hoặc thiếu quyền gọi hàm trả `AI_CONTEXT_UNAVAILABLE`.

Phép thử dùng khóa độc quyền để tạo tình huống chờ có kiểm soát. Chờ PostgreSQL xác nhận hai kết nối đang đợi, sau đó chỉ thay đổi A và cho cả hai tiếp tục. Kiểm tra riêng ba trường hợp thu hồi quyền, hết hạn yêu cầu và đổi phiên bản. B phải đọc được dữ liệu của B trong cả ba trường hợp. Phép thử này chưa bao phủ thời điểm sau khi SQL đã đọc xong và trước khi chuyển dữ liệu cho AI.

## Kết quả local ngày 30/12/2026

Build Release không có lỗi hay cảnh báo. Lần đo trong bảng đạt 22 nhóm kiểm tra, bao gồm 100 lượt đúng quyền và 100 lượt chéo trên cùng tiến trình. Tài khoản MCP không có quyền đọc hay ghi trực tiếp các bảng thử. Quá hạn chờ khóa và thu hồi quyền gọi hàm đều trả lỗi có kiểm soát rồi phục hồi khi gỡ chặn.

Sau phần kiểm tra chức năng, 9.000 lượt đọc hợp lệ đều khớp dữ liệu mong đợi. Mỗi đợt có 1.000 lượt luân phiên hai tổ chức. P95 và P99 là mốc thời gian mà 95% và 99% số lượt trong từng đợt đã hoàn tất. Đơn vị thời gian trong bảng là mili giây.

| Vòng | Giới hạn đồng thời | Thời gian đợt | P95 | P99 | CPU của MCP |
|---:|---:|---:|---:|---:|---:|
| 1 | 1 | 3282 | 5,62 | 6,85 | 2844 |
| 1 | 4 | 1483 | 6,34 | 18,77 | 422 |
| 1 | 8 | 677 | 8,67 | 11,32 | 422 |
| 2 | 4 | 834 | 5,90 | 8,46 | 609 |
| 2 | 8 | 593 | 8,55 | 10,54 | 344 |
| 2 | 1 | 2570 | 4,69 | 5,83 | 812 |
| 3 | 8 | 392 | 5,17 | 6,98 | 359 |
| 3 | 1 | 2195 | 3,95 | 4,89 | 906 |
| 3 | 4 | 621 | 4,03 | 5,08 | 516 |

Đỉnh bộ nhớ thường trú (PeakWorkingSet64) của tiến trình MCP trên Windows là 54,5 MiB trong lần đo ở bảng trên và 64,2 MiB trong lần thử chung tiến trình trước đó với 3.000 lượt. Máy Windows có thời điểm rất ít RAM trống. Chỉ số này không cho biết tổng bộ nhớ cần cấp cho container Linux. Chưa tính PostgreSQL, client, API, Redis, dữ liệu IFC hay mô hình AI. DOTNET_PROCESSOR_COUNT=2 không giới hạn CPU thực tế. Với hàng nghìn lượt dồn trong vài giây, đây là thử tải ngắn.

**Chạy lại trước khi đẩy nhánh** — Build Release sạch, 22 nhóm đạt và 9.000 lượt đọc đúng. RAM đỉnh của tiến trình MCP là 55,6 MiB. Với 8 lượt đồng thời, P95 của ba vòng lần lượt là 7,52 ms, 13,63 ms và 8,54 ms.

## Giới hạn trước khi dùng với người thật

- Mã cấp quyền được tạo bằng dữ liệu giả trong PostgreSQL và được client tin cậy giữ riêng. Đây là giả lập bước tiếp nhận của BE. Chưa xác minh đăng nhập, phiên thật, vòng đời cấp và thu hồi mã, hoặc xác thực giữa các container. Ai có cả mã và bộ ID tương ứng có thể dùng lại trong thời hạn. Không đưa mã cho model, FE hay ghi log.
- Chưa nối API, dữ liệu thật, công cụ đọc IFC, bản nháp, AI, tính phí #271 hay lịch sử #274. Không bật contextVersion. Thư mục này không chỉnh migration BE.
- Docker Desktop chưa kết nối được tại thời điểm kiểm tra. Chưa đo Docker hoặc EC2. Trước khi bật cần chạy trên môi trường thử tương đương EC2 cùng BE và Redis, so sánh thời gian API trước và sau, đo RAM, CPU, swap và số kết nối ở tải kéo dài. Kiểm tra lại quyền ngay trước khi gửi dữ liệu cho AI.
