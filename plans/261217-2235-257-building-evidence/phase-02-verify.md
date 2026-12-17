---
phase: 2
title: "Kiểm thử hồ sơ và quyền dịch vụ"
status: pending
priority: P1
dependencies: [1]
---

# Kiểm thử hồ sơ và quyền dịch vụ

## Mục tiêu

Thống nhất phân nhóm, xác nhận IFC và kiểm chứng suất theo quyền trên môi trường thử.

Chỉ bắt đầu khi có kết quả đối chứng của giai đoạn 1. Chỉ cho triển khai khi maintainer BE xác nhận một develop có đầy đủ nghiệp vụ. Bản kế hoạch này cho phép kiểm kê chỉ đọc trước quyết định đó.

## Tệp cần đối chiếu trên main 35a6096

- `Fire3D/Fire3D.Application/FireSafety/PlanDossier.cs`
- `Fire3D/Fire3D.AuthTests/BuildingPc06Tests.cs`
- `Fire3D/Fire3D.AuthTests/LearnerSessionsPostgresTests.cs`
- `Fire3D/Fire3D.AuthTests/BuildingTenantIsolationTests.cs`

## Công việc

- [ ] Lập test đỏ trước cho diện tích null, 0, sát và đúng từng ngưỡng. Xét nhóm cao nhất có thể kết luận. Khi dữ liệu thiếu còn ảnh hưởng nhóm, giữ nháp, trả trạng thái thiếu và danh sách trường còn thiếu, không dùng kết luận dưới ngưỡng. Dùng chung hàm cho Building và hồ sơ.
- [ ] Bổ sung danh mục chỉ đọc theo quyền cho tổ chức và cấu hình loại cho Admin. Chỉ cho tái dùng quy tắc được hỗ trợ. Thử Nhà ở tập thể trong dữ liệu thử, giữ mã Apartment/School. Kiểm tra mã tỉnh và cấp dưới, lưu địa chỉ lịch sử, số đọc/khai báo, người xác nhận, lý do và phiên bản. Chặn ghi đè phiên bản cũ và truy cập chéo tổ chức.
- [ ] Theo dõi upload, nhận việc, lỗi và thử lại theo revision/job. Chỉ trả GlobalId đã có bằng chứng. Thử hai yêu cầu start đồng thời trên suất cuối, cùng người trên hai máy, quyền khác và ranh giới hết hạn. Đếm bản ghi theo quyền và học viên, không theo QR.


<!-- Red team -->
Chạy hai yêu cầu bằng hai kết nối vào DB thử, ghi số bản ghi và quyền của từng kết quả. Bổ sung trường hợp hai tổ chức cố truy cập cùng revision. Không coi ca PostgreSQL bị bỏ qua là đạt.


<!-- Red team -->
Thử tài khoản của tổ chức B truy vấn lỗi và tệp của tổ chức A qua mã revision. Phải từ chối cả khi biết mã, không tiết lộ dữ liệu qua lỗi. Dùng BuildingTenantIsolationTests.cs làm điểm xuất phát. Kiểm tra cả đọc và gắn PDF nhầm công trình, kể cả hai công trình cùng tổ chức. BuildingPc06Profile.sql dòng 54, 64–68 chưa đủ chứng minh có lỗi truy cập qua API. Chỉ đề xuất sửa khi ca thử chứng minh sai phạm. Không đổi thời hạn phiên theo giả thuyết người dùng tự đặt được, vì LearnerSessions.cs dòng 41, 102 và 135 lấy giá trị từ cấu hình máy chủ có giới hạn.

## Kiểm tra và điều kiện hoàn tất

Chạy `ak host gate -- dotnet test Fire3D/Fire3D.AuthTests --filter "FullyQualifiedName~BuildingPc06|FullyQualifiedName~BuildingTenantIsolation|FullyQualifiedName~LearnerSessions"` trên PostgreSQL thử. Yêu cầu ca DB thực sự chạy, lưu kết quả đã ẩn danh.

## Giới hạn và xử lý khi có sai lệch

Sao lưu và thử khôi phục trước thay đổi DB. Triển khai bổ sung trước, giữ đọc mã cũ, dừng ghi mới nếu sai tenant, nhóm hoặc suất. Không xóa bản ghi đã cấp. Hoàn nguyên ứng dụng về bản tương thích, chỉ khôi phục DB theo quy trình có phê duyệt.

Chỉ sử dụng môi trường và dữ liệu thử được phép. Lưu kết quả đã ẩn danh theo mã ca, phiên bản, dự kiến, thực tế, người thử và ngày. Đánh dấu rõ ca chưa chạy.
