# BE #265 · Hướng dẫn duyệt và bật loại công trình

> Từ #268, kiểm tra `supportsTemplateCategories` trên danh mục Admin trước khi gắn mẫu. Nếu bằng `true`, làm theo [hướng dẫn tự động](automatic-category-templates.md) và bỏ qua bước gắn hai ID. Chỉ dùng các bước gắn mẫu thủ công dưới đây khi chưa chuyển chế độ.

Admin nhập ngưỡng theo tài liệu nguồn. Chuyên viên PCCC được giao kiểm tra và quyết định. Khi đủ điều kiện, Admin bật loại để tổ chức chọn khi tạo hoặc sửa công trình. Đợt này chỉ thay BE. FE cần bổ sung màn hình gắn mẫu, trước mắt thao tác trên Swagger.

## Nâng cấp

Chạy migration `20261228130000_ReviewedBuildingCategories` sau `ConfirmedBuildingRiskGroup` trên bản sao dữ liệu trước khi triển khai API. Kiểm tra đúng hai phiên bản nhập từ hệ thống cũ có `baseline = true`, trạng thái bật và tên hiển thị của hai loại được giữ nguyên. Không tự gán người duyệt cho hai dòng này. Bản nhập giữ ngưỡng từ #266 và dùng ngày hiệu lực 01/07/2025 của [Nghị định 105/2025/NĐ-CP](https://vanban.chinhphu.vn/?classid=0&docid=213702&pageid=27160).

Migration chỉ tiến. Sao lưu trước khi nâng cấp. Nếu cần khôi phục, dừng ghi và khôi phục đồng bộ bản sao cùng API cũ. Tránh dùng API cũ sau khi đã thêm loại mới. Kiểm tra log migration, quyền runtime và quyền của chủ các hàm SQL trước khi bật ghi.

## Thử trên Swagger

Dùng các tài khoản riêng theo từng vai trò. Các số dưới đây chỉ là dữ liệu thử. Không dùng để phân loại công trình thật.

1. Admin gọi `GET /api/admin/building-categories`. Kiểm tra `supportsReview`. Với mỗi mục, `latest` là lần gửi gần nhất, `approved` là bản đã duyệt có hiệu lực. Hai giá trị có thể khác nhau.
2. Admin gọi `POST /api/admin/building-categories`, gửi `Idempotency-Key` mới cho mỗi lần gửi độc lập. Khi mất phản hồi, gửi lại cùng khóa và cùng nội dung.

```json
{
  "label": "Loại thử nghiệm theo diện tích",
  "calculation": "AreaOnly",
  "group1": { "floors": null, "areaSquareMeters": 3000 },
  "group2": { "floors": null, "areaSquareMeters": 1500 },
  "legal": {
    "document": "Tài liệu thử nghiệm",
    "section": "Mục thử nghiệm",
    "effectiveDate": "2025-01-01",
    "sourceUrl": "https://example.org/test"
  },
  "scopeNote": "Dữ liệu minh họa. Chưa đánh giá phạm vi Phụ lục I."
}
```

3. Lưu `code` và `latest.versionId` từ phản hồi 201. Admin xem `GET /api/admin/reviews?kind=BuildingCategory`. Khi chưa có chuyên viên phù hợp, yêu cầu ở trạng thái Submitted. Hàng chờ sẽ thử phân công lại khi có người. Admin có thể chuyển người qua `POST /api/admin/reviews/{id}/reassign` kèm `expertId` và `reason`.
4. Chuyên viên mở `GET /api/expert/reviews?kind=BuildingCategory`, rồi `GET /api/expert/reviews/{id}` với id phiên bản. Xem `buildingCategory.proposed`, `current`, `affectedBuildings` và mở tài liệu gốc để đối chiếu. Số ảnh hưởng đếm công trình chưa xóa có kết quả tính khác nếu dùng đề xuất. Mục này không gắn tổ chức, công trình hay bản IFC.
5. Chỉ chuyên viên được phân công gọi `POST /api/expert/reviews/{id}/approve` hoặc `/reject` với ETag của **lần thẩm định** trong `If-Match` và `Idempotency-Key`. Khi từ chối, gửi `reason`. Mỗi lần chỉnh ngưỡng, Admin gọi `POST /api/admin/building-categories/{code}/versions` với nội dung bước 2 bỏ `label`, ETag của **loại công trình** và khóa mới. Bản đã duyệt có số phiên bản lớn nhất trong các bản đến ngày hiệu lực theo giờ Việt Nam được áp dụng. Bản chờ, bị từ chối hoặc chưa đến hạn chưa thay đổi kết quả hiện tại.
6. Admin tìm hai **ID phiên bản** qua `GET /api/admin/library/items` và `GET /api/admin/library/items/{id}`. Chọn hai phiên bản Published thuộc ScenarioTemplate đang bật, kiểm tra `payload.state.workingHours` lần lượt là InHours và OffHours.
7. Gọi `GET /api/admin/building-categories/{code}/templates`, lấy ETag mới nhất kèm dấu ngoặc kép, rồi gọi `PUT` cùng đường dẫn với `If-Match`. Thay hai UUID minh họa bằng ID vừa chọn.

```json
{
  "inHoursTemplateVersionId": "11111111-1111-4111-8111-111111111111",
  "offHoursTemplateVersionId": "22222222-2222-4222-8222-222222222222"
}
```

8. PUT thay cả hai ô. Chỉ loại đang ẩn mới được để trống một ô. Khi `activationBlockers` rỗng, dùng ETag mới gọi `PUT /api/admin/building-categories/{code}` với `{"label":"Loại thử nghiệm theo diện tích","ruleKey":null,"isActive":true}`. Giữ nguyên ruleKey của loại cũ. Hai loại có sẵn được miễn điều kiện gắn mẫu để bảo toàn luồng đang chạy.
9. Organization gọi `GET /api/building-categories`, chỉ cho chọn `isActive=true`, hiển thị `scopeNote`. Dùng `code` làm `buildingType`. Kiểm tra nhóm ở chi tiết, danh sách và hồ sơ trước và sau xác nhận. Hồ sơ đã xác nhận giữ nhóm tại thời điểm xác nhận khi nguồn còn khớp.

## Xử lý trên FE

- `FloorsOrArea` dùng số tầng **hoặc** tổng diện tích sàn. Kiểm tra Nhóm 1 trước. `AreaOnly` chỉ xét diện tích và yêu cầu số tầng ngưỡng để trống. Bằng ngưỡng được tính vào nhóm. Thiếu diện tích chỉ kết luận khi riêng số tầng đã chứng minh Nhóm 1.
- `BelowThreshold` chỉ cho biết chưa đạt hai ngưỡng đã nhập. Form hiện chưa có mức tối thiểu Phụ lục I. FE cần tránh tự kết luận nghĩa vụ PC06. BE không kiểm chứng nội dung trang web của tài liệu.
- 422 trả lỗi theo đường dẫn trong `errors`. Khi `CATEGORY_NOT_READY`, đọc `errors.activationBlockers` gồm NotApproved, NotEffective, MissingInHoursTemplate và MissingOffHoursTemplate.
- 409 CATEGORY_NAME_TAKEN yêu cầu đổi tên. CATEGORY_VERSION_PENDING yêu cầu xử lý lần gửi trước. TEMPLATE_IN_USE yêu cầu đổi mẫu hoặc tắt loại trước khi ẩn mẫu. Khi mẫu đã bị ẩn, cần kiểm tra lại hai ô trước khi bật loại.
- 412 yêu cầu tải lại và đối chiếu dữ liệu, sau đó gửi yêu cầu mới. 428 yêu cầu bổ sung If-Match. Sau khi thử lại bằng khóa cũ, tải lại trạng thái hiện tại vì phản hồi được lưu có thể đã cũ.
- Việc gắn hai mẫu chỉ xác định phiên bản yêu cầu để kích hoạt. Việc áp dụng mẫu vào kịch bản vẫn theo luồng thư viện hiện có.
