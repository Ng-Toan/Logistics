# LOG-25 — PostgreSQL: chưa thực thi, chỉ hướng dẫn cho lần được phép sau

Chỉ đạo hiện tại: không provisioning, không Docker, không kết nối DB và không chạy SQL.
Không chạy `log25-acceptance.ps1 -Action Provision/Schema/PgTests` trong lượt này.
Pull/build/mở app bình thường không tự tạo container hoặc áp migration.

## Điều kiện trước lần kiểm PostgreSQL sau

- Người sở hữu tự chọn môi trường được phép, PostgreSQL major 18.
- Không dùng logistics-postgres:5433/LogisticsDB hoặc database team.
- Xác minh host/port/database/role và identity trước mỗi bước ghi.
- Không dùng lại dữ liệu test tay hoặc tự xóa/recreate database chưa được cho phép.
- Schema mới: baseline + sáu migration legacy + **một** migration LOG-25 theo
  [manifest](log25-migration-manifest.md). Không áp toàn bộ thư mục bằng glob.
- Nếu từng dùng năm file cũ ở test riêng: giữ nguyên DB đó, backup, chọn DB mới rỗng;
  không chồng file tổng hợp lên schema cũ. Không tự xóa dữ liệu test tay.

## Các biến opt-in của test (chỉ nhập trong terminal test riêng)

| Key | Tác dụng |
|---|---|
| LOGISTICS_LOG25_TEST_DATABASE | Connection riêng cho preflight/workflow/foundation; không fallback DB ứng dụng |
| LOGISTICS_LOG25_ALLOW_WRITE_TESTS=YES | Cho phép fixture ghi dữ liệu tổng hợp; không tự áp migration trong workflow |
| LOGISTICS_LOG25_UPGRADE_DATABASE | DB **rỗng** riêng tên test_log25_upgrade_<suffix>, login log25_runner; test này có áp DDL |

Guard từ chối database test tay `test_log25_manual`, tên không đúng test_log25_*,
SearchPath/Multiplexing không an toàn và identity không khớp. Không in password/connection đầy đủ.

## Lệnh sẽ làm thay đổi dữ liệu test — CHƯA chạy

Sau khi được phép và đã thiết lập kết nối riêng an toàn trong process:

```powershell
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj --no-restore --filter FullyQualifiedName~QuotationPostgreSqlPreflightTests --results-directory $log25ResultsOutsideRepo --logger 'trx;LogFileName=preflight.trx'
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj --no-restore --filter 'FullyQualifiedName~QuotationPostgreSqlWorkflowTests|FullyQualifiedName~ContractFoundationPostgreSqlTests' --results-directory $log25ResultsOutsideRepo --logger 'trx;LogFileName=workflows.trx'
dotnet test tests/Logistics.IntegrationTests/Logistics.IntegrationTests.csproj --no-restore --filter FullyQualifiedName~QuotationPostgreSqlUpgradeTests --results-directory $log25ResultsOutsideRepo --logger 'trx;LogFileName=upgrade.trx'
```

Lệnh cuối áp baseline/legacy/migration tổng hợp vào DB upgrade rỗng. Fixture có báo giá,
hợp đồng, payment PENDING, token và audit giả lập để so fingerprint trước/sau; không gọi
VNPay hoặc tạo giao dịch bên ngoài. Test kiểm tiền lịch sử lẻ bị chặn mà không sửa dữ liệu.

Các test mới chỉ biên dịch; không lấy compile/skip hoặc InMemory làm bằng chứng PostgreSQL.
Nhánh mới hợp đồng/PDF/ký/outbox còn cần nghiệm thu transaction, rollback và race trên DB thật.
