---
phase: 1
title: "Chốt nhánh và đường cơ sở"
status: pending
priority: P1
dependencies: []
---

# Chốt nhánh và đường cơ sở

## Mục tiêu

Đối chiếu lịch sử, hợp đồng dữ liệu và cách tính suất trước khi chọn phạm vi tích hợp.

Chỉ cho triển khai khi maintainer BE xác nhận một develop có đầy đủ nghiệp vụ. Bản kế hoạch này cho phép kiểm kê chỉ đọc trước quyết định đó.

## Tệp cần đối chiếu trên main 35a6096

- `Fire3D/Fire3D.Application/Buildings/BuildingFacility.cs`
- `Fire3D/Fire3D.Application/Buildings/BuildingValidation.cs`
- `Fire3D/Fire3D.Infrastructure/Persistence/Sql/BuildingPc06Profile.sql`
- `Fire3D/Fire3D.Infrastructure/Persistence/Sql/RuntimeRubricMetrics.sql`

## Công việc

- [ ] Chạy `git rev-list --left-right --count origin/develop...origin/main` và `git diff --name-status origin/develop origin/main -- Fire3D`. Ghi hai SHA, danh sách migration phụ thuộc, bộ test và API cần cho hồ sơ, upload và phiên học. Mốc khảo sát là 0/461, không dùng số này làm điều kiện cố định.
- [ ] Đề nghị maintainer chọn PR đồng bộ có kiểm soát về develop nếu toàn bộ thay đổi được phép, hoặc tích hợp riêng chuỗi phụ thuộc được duyệt. Phương án sau tránh mang theo tính năng khác nhưng có thể thiếu migration. Dừng nếu chưa khớp lịch sử DB và hợp đồng khách hàng. Không tự merge hoặc cherry-pick.
- [ ] Sau khi có quyết định, kiểm tra lại các tệp trên develop mới, mã loại cũ, form cũ, hồ sơ đã khóa và ranh giới tenant. Lập ma trận đầu vào / API / kết quả, chia sẻ hợp đồng với FE, AI và Mobile trước mọi thay đổi.


<!-- Red team -->
Kiểm tra `git ls-tree origin/develop -- Fire3D` và `git cat-file -e origin/develop:Fire3D/Fire3D.Application/Buildings/BuildingFacility.cs` trước khi so sánh. Nếu tệp vắng, ghi rõ thiếu trong bảng chênh lệch. Không thể dùng cây thư mục hiện diện để kết luận đã sẵn sàng.

## Kiểm tra và điều kiện hoàn tất

Có xác nhận bằng văn bản của maintainer và SHA develop chứa các thành phần cần thiết. Nếu thiếu, giữ nhãn need decisions và chỉ bàn giao bảng chênh lệch.

## Giới hạn và xử lý khi có sai lệch

Không áp migration, triển khai production hay xử lý thay BE #253. Mọi thay đổi dữ liệu về sau cần bản sao lưu đã kiểm tra khả năng khôi phục và chiến lược tương thích hồ sơ cũ.

Chỉ sử dụng môi trường và dữ liệu thử được phép. Lưu kết quả đã ẩn danh theo mã ca, phiên bản, dự kiến, thực tế, người thử và ngày. Đánh dấu rõ ca chưa chạy.
