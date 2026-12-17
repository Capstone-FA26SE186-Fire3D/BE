---
title: "Dữ liệu công trình và suất học viên"
description: "Cùng một công trình phải có kết luận phân nhóm nhất quán trên màn khai báo và trong hồ sơ. Tổ chức phải giải thích được vì sao số suất thay đổi."
status: pending
priority: P1
issue: 257
branch: plan/issue-257-building-evidence
tags: [review-3, be]
created: 2026-12-17
---

# Dữ liệu công trình và suất học viên

[BE #257](https://github.com/Capstone-FA26SE186-Fire3D/BE/issues/257) · Review 3 · Góp ý 1, 2, 3, 5, 7, 8, 12, 20 · develop `df69fa9`

Cùng một công trình phải có kết luận phân nhóm nhất quán trên màn khai báo và trong hồ sơ. Tổ chức phải giải thích được vì sao số suất thay đổi.

**Điều kiện thực hiện.** Chỉ cho triển khai khi maintainer BE xác nhận một develop có đầy đủ nghiệp vụ. Bản kế hoạch này cho phép kiểm kê chỉ đọc trước quyết định đó.

## Phases

| # | Phase | Status |
|---|---|---|
| 1 | [Chốt nhánh và đường cơ sở](./phase-01-start.md) | Pending |
| 2 | [Kiểm thử hồ sơ và quyền dịch vụ](./phase-02-verify.md) | Pending |

## Tiêu chí nghiệm thu

- [ ] Cho lưu nháp. Chung cư 4 hoặc 5 tầng thiếu diện tích phải báo chưa đủ dữ liệu nếu diện tích có thể đổi nhóm. Trường hợp 7 tầng đã xác định được Nhóm 1 theo quy tắc hiện tại. Kiểm tra cả sát ngưỡng và đúng ngưỡng ở hai loại.
- [ ] Giữ mã Apartment và School. Đề xuất danh mục do API cung cấp, tái sử dụng quy tắc hiện có cho Nhà ở tập thể trên dữ liệu thử. Loại thiếu quy tắc chưa được phát hành. Chưa mở thêm loại huấn luyện thật khi chưa chốt phạm vi.
- [ ] Kiểm tra mã địa phương thuộc đúng tỉnh. Đọc được địa chỉ cũ. Giữ riêng số liệu IFC, số khai báo, bản xác nhận và lý do chênh lệch theo phiên bản. Chỉ người được phân quyền mới được xác nhận.
- [ ] Chứng minh quy trình lưu file, nhận việc, thử lại và truy vấn lỗi không lẫn tổ chức hay phiên bản. Giữ mã lỗi và các GlobalId từ worker khi có, không đoán vị trí.
- [ ] Kiểm chứng quét, tải, bắt đầu học, học lại cùng quyền, đổi công trình, hết kỳ và hai người tranh suất cuối. Không đổi đơn vị tính phí. So sánh số suất trước và sau ở DB thử nghiệm.

## Căn cứ và giới hạn

Trên `main` tại `35a6096`, `Fire3D/Fire3D.Application/Buildings/BuildingFacility.cs` dòng 17–34 giới hạn hai loại. Diện tích có thể trống nhưng hàm vẫn trả nhóm. `BuildingPc06Profile.sql` dòng 12 cũng giới hạn hai mã. `RuntimeRubricMetrics.sql` dòng 217 tìm suất bằng quyền dịch vụ và học viên. `develop` tại `df69fa9` chưa có `BuildingRiskGroup`. Phải đối chiếu nhánh trước khi giao việc sửa code. Không đồng bộ nhánh trong issue này.

Không áp migration, triển khai production hay xử lý thay BE #253. Mọi thay đổi dữ liệu về sau cần bản sao lưu đã kiểm tra khả năng khôi phục và chiến lược tương thích hồ sơ cũ.

## Validation Log

Ngày 17/12/2026, chủ dự án xác nhận tạo issue theo bản dự thảo, lập kế hoạch cho sáu repo và hoãn gameplay. Kế hoạch chỉ mô tả công việc, chưa có kết quả chạy sản phẩm.

### Verification Results

Đã so nội dung với issue, phiên bản nguồn, đường dẫn từng tệp, phạm vi ngoài gameplay và tiêu chí của cả hai giai đoạn. Điều kiện còn thiếu là lựa chọn đường tích hợp. Giai đoạn 2 vẫn bị chặn.

## Red Team Review

**Giai đoạn 2.** Quyền được khóa khi cấp suất. Phải đo bằng hai giao dịch thực và xác minh đúng một suất cuối. Không suy luận chỉ từ màn hình. Căn cứ tại `RuntimeRubricMetrics.sql:214–222`. Chạy hai yêu cầu bằng hai kết nối vào DB thử, ghi số bản ghi và quyền của từng kết quả. Bổ sung trường hợp hai tổ chức cố truy cập cùng revision. Không coi ca PostgreSQL bị bỏ qua là đạt.

Không coi diff toàn thư mục là rỗng. Kiểm tra trực tiếp tại hai SHA cho thấy 853 tệp thay đổi trong Fire3D. Thiếu lớp phân nhóm mới là lý do giữ chặn.

**Kiểm tra dữ liệu trong giai đoạn 2.** Thử tài khoản của tổ chức B truy vấn lỗi và tệp của tổ chức A qua mã revision. Phải từ chối cả khi biết mã, không tiết lộ dữ liệu qua lỗi. Dùng BuildingTenantIsolationTests.cs làm điểm xuất phát. Kiểm tra cả đọc và gắn PDF nhầm công trình, kể cả hai công trình cùng tổ chức. BuildingPc06Profile.sql dòng 54, 64–68 chưa đủ chứng minh có lỗi truy cập qua API. Chỉ đề xuất sửa khi ca thử chứng minh sai phạm. Không đổi thời hạn phiên theo giả thuyết người dùng tự đặt được, vì LearnerSessions.cs dòng 41, 102 và 135 lấy giá trị từ cấu hình máy chủ có giới hạn.

### Whole-Plan Consistency Sweep

Đã đọc lại plan.md, phase-01-start.md và phase-02-verify.md. Đã đối chiếu liên kết, thứ tự, trách nhiệm và ranh giới dữ liệu giữa hai giai đoạn. Không phát hiện mâu thuẫn giữa các tệp. Các kết quả chưa đo không được tính là đã đạt.

## Quyết định còn mở

Maintainer BE cần xác nhận cách tích hợp chuỗi phụ thuộc từ main và SHA develop có thể dùng. Chưa được triển khai.
