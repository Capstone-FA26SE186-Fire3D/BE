# Game 2D FET3D hiện lên trên web như thế nào?

```mermaid
flowchart LR
    A[Organization upload IFC] --> B[BE tạo job Geometry]
    B --> C[Geometry Worker tạo GLB và trích xuất mặt bằng]
    C --> D[(S3 lưu map2d.json)]
    C --> E[BE xác minh bản đồ]
    E --> F[BE cấp URL tải cho phiên bản đã lưu]
    D --> G[Trình duyệt tải bản đồ]
    F --> G
    G --> H[Web Worker dựng lưới di chuyển]
    I[Snapshot kịch bản] --> H
    H --> J[Canvas vẽ game]
```

## Từ IFC đến bản đồ 2D

Worker dựng GLB và metadata từ IFC. Sau khi bước chính đạt QA, tiến trình Python đọc GLB và metadata để lấy mặt bằng theo cao độ. Sàn, tường, cột và cửa được mô tả bằng đa giác. Mỗi điểm trên mặt bằng có tọa độ `[x, z]` theo mét trong hệ GLB Y-up. Worker ghi liên kết cầu thang khi kiểm tra được cả hai đầu kết nối với sàn.

## BE cung cấp gì khi bấm Chơi thử 2D?

Worker tải `map2d.json` lên S3 và báo cho BE qua `/map-preview`. PostgreSQL lưu mã bản đồ, revision IFC, lần xử lý, GLB tương ứng, vị trí file và checksum.

Khi Organization bấm **Chơi thử 2D**, FE gọi `GET /api/scenario-versions/{versionId}/web-preview`. BE kiểm tra quyền với công trình và so GLB đã ghim trong phiên bản kịch bản với kết quả Geometry được chấp nhận. Nếu khớp, BE trả mã bản đồ, checksum và URL tải S3 có hiệu lực 5 phút. Trình duyệt tải file trực tiếp từ S3.

## Từ JSON đến game trên màn hình

| Bước | Việc trình duyệt thực hiện |
|---|---|
| Dựng mặt bằng | Web Worker kiểm tra file rồi chuyển các đa giác thành lưới 10 × 10 cm. Sàn và cửa mở là các vùng có thể đi qua nếu đủ khoảng trống. |
| Ghép kịch bản | Snapshot đã lưu cung cấp điểm xuất phát, đích, lửa hoặc khói và cửa hoặc cầu thang bị chặn. FE đổi tọa độ từ hệ của tầng sang hệ GLB rồi đặt từng đối tượng vào ô tương ứng. |
| Kiểm tra đường đi | FE duyệt các ô và liên kết cầu thang để kiểm tra có thể đi từ điểm xuất phát tới ít nhất một đích. |
| Vẽ và điều khiển | Canvas vẽ tầng hiện tại. Người chơi dùng WASD hoặc phím mũi tên để đi và E tại cầu thang. FE xử lý từng bước di chuyển và đồng hồ ngay trong trình duyệt. |

**Ví dụ.** Cùng một chung cư, kịch bản A đặt lửa ở tầng 1. Kịch bản B đặt khói ở tầng 3 và khóa một cửa. Hai kịch bản dùng chung bản đồ kiến trúc. FE dùng snapshot tương ứng để đặt nguy hiểm và tính đường đi qua các cửa còn mở.

## Câu nói khi bảo vệ

> Từ IFC, Geometry Worker tạo mô hình 3D và trích xuất mặt bằng thành JSON. Backend xác minh bản đồ thuộc đúng công trình và phiên bản kịch bản rồi cấp quyền tải. Trình duyệt ghép mặt bằng với điểm xuất phát, điểm đích và các vị trí nguy hiểm, sau đó vẽ bằng Canvas. Organization dùng bản này để kiểm tra bố trí và đường đi trước khi thử gói Android.

Ký hiệu lửa và khói thể hiện các điểm nguy hiểm đã đặt. Gói Android phục vụ bước kiểm tra mô phỏng 3D.
