# Entity và EF mapping theo SQL v3

Nguồn schema là `database/reference/logistics_schema_reference.sql`. Docker mount trực tiếp file này vào `/docker-entrypoint-initdb.d/01-schema.sql`. Script khởi tạo chỉ chạy khi volume PostgreSQL chưa được khởi tạo.

Model gồm 47 entity và 531 cột. Entity/configuration phải khớp tên cột, kiểu, nullability, precision, giá trị mặc định, CHECK và khóa ngoại của SQL. Các enum được chuyển sang mã UPPER_SNAKE_CASE bằng converter hiện có; không đổi số của các enum còn được giữ chỉ để sắp xếp lại danh sách.

Các thay đổi theo schema mới:

- Customer/Supplier dùng `IsActive` với mặc định true; không còn thuộc tính hoặc enum Status riêng.
- CargoLot có `SupplementSource` nullable (`UNCOLLECTED`, `WAREHOUSE_RETURN`) và `SupplierStockConfirmedAt` nullable.
- Các enum Request, Contract, Payment, Payroll, Account, Readiness, Quotation và WorkSchedule chỉ chứa mã hợp lệ trong SQL.
- Offer theo Trip/Driver, phân công theo Trip, phiên bản tuyến và đề xuất điều phối theo Trip là quan hệ nhiều bản ghi lịch sử. Index unique có điều kiện không biến chúng thành quan hệ một–một.
- Các ID số dùng identity ALWAYS như SQL. `RowVersion` là bigint concurrency token, được trigger tăng và EF đọc lại sau INSERT/UPDATE. `UpdatedAt` trên các bảng có trigger cập nhật phiên bản cũng được đọc lại sau lưu.
- Khóa ngoại và index theo thuộc tính được khai báo rõ trong configuration; không dùng convention tạo thêm index khóa ngoại ngoài schema.

SQL tiếp tục quản lý function, trigger và 10 index biểu thức `lower(...)`. EF không biểu diễn các index này bằng index cột thông thường vì sẽ làm mất tính duy nhất không phân biệt hoa/thường. Không dùng `EnsureCreated`, `GenerateCreateScript` hoặc migration tự sinh để thay thế file SQL đầy đủ. Mapping không tự triển khai các workflow trong service.

Khi trigger thay đổi bản ghi liên quan (ví dụ phân công cập nhật Driver hiện tại và phiên bản của Trip), service cần reload bản ghi đang được tracking trước thao tác tiếp theo. EF chỉ tự đọc lại giá trị generated của bản ghi mà nó trực tiếp INSERT/UPDATE.

## Kiểm tra tự động

```powershell
dotnet build --no-restore --verbosity minimal
dotnet test --no-build --no-restore --verbosity minimal
git diff --check
```

Unit test đọc trực tiếp SQL tham chiếu được copy vào thư mục output. Test đối chiếu toàn bộ bảng/cột/khóa/CHECK/index theo thuộc tính, enum và metadata concurrency; test tracking nhiều bản ghi lịch sử cho cùng Trip/Driver.

## Kiểm tra với PostgreSQL thật

Tạo một database thử nghiệm riêng có tên bắt đầu bằng `entity_sync_` hoặc `test_`, rồi restore SQL tham chiếu vào database đó. Không dùng database local/Docker chứa dữ liệu của dự án. Cung cấp connection string qua biến môi trường trong phiên PowerShell:

```powershell
$env:LOGISTICS_TEST_DATABASE = '<connection string của database thử nghiệm>'
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj --no-build --no-restore --verbosity minimal
Remove-Item Env:LOGISTICS_TEST_DATABASE
```

Ba integration test kiểm tra query cả 47 entity, lưu hai lần liên tiếp và từ chối writer dùng RowVersion cũ, cùng việc lưu `IsActive=false` khi mặc định SQL là true. Các test ghi dữ liệu dùng transaction và rollback; identity sequence có thể tăng. Khi không cung cấp biến môi trường, ba test này được đánh dấu skipped, không được coi là đã kiểm tra PostgreSQL.

## Kiểm tra thủ công sau khi cập nhật Docker

1. Xác nhận Docker đã khởi tạo đúng SQL v3 và có 47 bảng.
2. Chạy API với cấu hình bí mật hiện có, kiểm tra `/health` và đăng nhập Admin.
3. Thử refresh/logout; kiểm tra thông tin đăng nhập và khóa tài khoản được lưu đúng. Không commit `.env`, connection string thật, mật khẩu hoặc token.

Kiểm tra model/integration ở trên không thay thế kiểm thử endpoint, quyền truy cập hoặc workflow lấy/giao, thanh toán, bổ sung hàng và lương khi triển khai các task tương ứng.
