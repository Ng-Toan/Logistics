# Chạy Logistics local

API mặc định dùng HTTPS `https://localhost:7202/`, đồng thời lắng nghe HTTP 5265.
WPF và Driver Web gọi thẳng HTTPS 7202 để giữ Authorization, không đi qua redirect.
Chạy lệnh từ thư mục gốc repo. Hướng dẫn hỗ trợ Windows PowerShell 5.1 và PowerShell 7.

## Chuẩn bị một lần trên mỗi máy

Giữ connection string, JWT signing key và SMTP trong User Secrets của API theo
[hướng dẫn authentication](authentication.md). Không chia sẻ secrets.json hoặc
đưa credential vào Git. Giữ nguyên DB đang dùng; hướng dẫn này không chạy migration/seed.

```powershell
dotnet dev-certs https --trust
```

DbUp vẫn quản lý migration: `Migrations:AutoMigrate=true` cho phép tự áp migration
pending khi API chạy trong Development. Không hướng dẫn tắt thường trực. Với DB
đã được quản lý và đối chiếu đúng journal, có thể bật bằng User Secrets:

```powershell
dotnet user-secrets set 'Migrations:AutoMigrate' 'true' --project src/Backend/Logistics.Api
```

Với DB chưa rõ lịch sử, kiểm tra trước bằng lệnh chỉ đọc journal:

```powershell
dotnet run --project src/Backend/Logistics.Api -- --database-command status
```

`Managed` và checksum hợp lệ cho biết runner nhận diện được lịch sử; xem cả danh
sách Pending trước khi cho phép migrate. Nếu DB chưa có journal, đã áp SQL thủ công,
hoặc có checksum/schema khác, cần đối soát trước khi dùng verify/adopt/migrate.
Không tự chèn journal, chạy lại SQL hoặc reset DB để vượt kiểm tra. Các lệnh
database-command thoát trước readiness email, HTTP host, seeder và workers.
Production không tự migrate qua startup; dùng quy trình DbUp CLI có kiểm soát.

Muốn gửi báo giá thật, trước tiên kiểm tra hàng đợi và người nhận trên DB được phép
bằng thao tác chỉ đọc. Bật worker có thể gửi ngay job PENDING đã tồn tại. Chỉ dùng
email test được phép; không bật trên DB chứa hàng đợi chưa đối soát.

Sau khi đã kiểm tra, chuẩn bị keyring bền vững ngoài repo và bật gửi:

```powershell
$quotationKeyring = Join-Path $env:LOCALAPPDATA 'Logistics/QuotationDelivery/keyring'
New-Item -ItemType Directory -Force -Path $quotationKeyring | Out-Null
dotnet user-secrets set 'QuotationDelivery:KeyRingPath' "$quotationKeyring" --project src/Backend/Logistics.Api
dotnet user-secrets set 'QuotationDelivery:PublicBaseUrl' 'https://localhost:7202' --project src/Backend/Logistics.Api
dotnet user-secrets set 'QuotationDelivery:Enabled' 'true' --project src/Backend/Logistics.Api
```

SMTP dùng chung với xác minh Customer; không tạo bộ credential khác. Thời gian
mặc định đã có trong code: lease 120 giây, SMTP timeout 60 giây, poll 5 giây.
ApplicationName mặc định `Logistics.QuotationDelivery`; giữ nguyên cùng keyring
để đọc được payload cũ. Không xóa keyring khi nâng cấp/restart.

`OnlyQuotationNumber` và `OnlyRecipient` là tùy chọn giới hạn gửi thử, không bắt buộc.
Nếu đã từng bật, chỉ bỏ sau khi kiểm tra lại hàng đợi và xác nhận phạm vi người nhận:

```powershell
dotnet user-secrets remove 'QuotationDelivery:OnlyQuotationNumber' --project src/Backend/Logistics.Api
dotnet user-secrets remove 'QuotationDelivery:OnlyRecipient' --project src/Backend/Logistics.Api
```

Email mặc định tắt trong file cấu hình chia sẻ. Enabled=false: API vẫn chạy, worker
không truy cập hàng đợi hoặc SMTP. Enabled=true nhưng options/keyring/SMTP chưa
hợp lệ: Development vẫn chạy các module khác; phát hành/resend trả 503, không báo
gửi thành công. Worker kiểm readiness trước expire/claim, không đổi trạng thái job
khi cấu hình chưa sẵn sàng, chỉ log một lần trong mỗi đợt lỗi cấu hình của worker.
Đổi User Secrets cần restart API; không tự reload provider/đổi ApplicationName.
Lỗi SMTP production vẫn giữ validation startup; không áp dụng dung thứ Development
vào Production. Readiness không gửi email, không xác thực SMTP và không kiểm DB.
Nếu đường dẫn keyring đã cấu hình hợp lệ và tuyệt đối, Development tự tạo thư mục
còn thiếu, giữ nguyên khóa đã có. Production không tự tạo thư mục theo cơ chế này.
Readiness thành công không thay thế test nhận email thật.

Để chỉ kiểm cấu hình thực tế mà không chạy migration, seeder, worker hoặc HTTP host:

```powershell
dotnet run --project src/Backend/Logistics.Api -- --check-local-configuration=true
```

Chế độ này có thể tạo thư mục keyring Development còn thiếu, không thay khóa cũ;
exit code 1 nghĩa cấu hình email chưa sẵn sàng, không có host/worker được khởi động.

## Storage và font cho hợp đồng local

Export PDF và upload bằng chứng cần `ContractStorage:RootPath`: đường dẫn tuyệt đối,
bền vững, ngoài repository và ngoài mọi thư mục `wwwroot`. Mỗi user Windows dùng
thư mục riêng trong LocalAppData; chỉ lưu đường dẫn thực vào User Secrets của API.
Nếu đã cấu hình storage khác có tài liệu, giữ nguyên và đối soát trước khi đổi;
không tự di chuyển, ghi đè hoặc xóa file. Không đặt storage trong `bin`, `obj` hay
thư mục tạm, và không dùng chung thư mục với keyring.

Chuẩn bị một lần trên mỗi máy, từ gốc repo (PowerShell 5.1/7):

```powershell
$contractStorage = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Logistics\Contracts\storage'
[void][IO.Directory]::CreateDirectory($contractStorage)
$probe = Join-Path $contractStorage ('.storage-probe-' + [guid]::NewGuid().ToString('N') + '.tmp')
$created = $false
try {
    $stream = [IO.FileStream]::new($probe, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $created = $true
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes('Contract storage probe')
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Flush($true)
    } finally { $stream.Dispose() }
    if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($probe)) -ne [Convert]::ToBase64String($bytes)) {
        throw 'Storage đọc lại không khớp.'
    }
} finally {
    if ($created) { Remove-Item -LiteralPath $probe -ErrorAction Stop }
}
dotnet user-secrets set 'ContractStorage:RootPath' $contractStorage --project src/Backend/Logistics.Api
```

Phép thử dùng tên GUID và `CreateNew`, chỉ dọn đúng file tạm vừa tạo. Chạy API bằng
cùng user Windows đã thử quyền. Nếu dùng user/service khác, cần kiểm tra lại quyền
của user đó. Không xóa file `.bin` khi export/upload timeout: có thể có kết quả chưa
rõ hoặc file chưa được metadata tham chiếu, cần đối soát riêng.

PDF dùng font Segoe UI của Windows (`segoeui.ttf` và `segoeuib.ttf` trong thư mục
Fonts) khi không có override. Kiểm tra cả hai file tồn tại và đọc được. Nếu dùng
font TTF riêng có quyền sử dụng, cấu hình biến môi trường của tiến trình API
`LOGISTICS_CONTRACT_FONT_REGULAR` và `LOGISTICS_CONTRACT_FONT_BOLD` trỏ tới file
thực ngoài repo; resolver hiện đọc trực tiếp biến môi trường, không đọc hai tên
này từ User Secrets. Không commit hoặc tự phân phối font Windows.

Upload PDF/JPG/JPEG/PNG dùng parser PDF và decoder SkiaSharp thực. Giữ native asset
đúng kiến trúc đi cùng build/publish, đặc biệt `libSkiaSharp.dll` trên Windows.
PDF bằng chứng không mã hóa, tối đa 100 trang; ảnh một frame, tối đa 16 triệu pixel.
Giới hạn mặc định: 10 file, 5.000.000 byte/file, tổng 10.000.000 byte; tên, MIME và
nội dung phải phù hợp. `ContractBusiness` phải hợp lệ; giới hạn server trả qua
`/api/contracts/limits` là nguồn kiểm tra của WPF, không tự tăng để vượt validation.

Export/upload không cần bật `ContractEmail` hay cấu hình payment adapter. Giữ email
hợp đồng tắt khi chỉ test PDF/bằng chứng.

**Ghi nhận hoàn tất ký** còn cần keyring hợp đồng để lưu payload job an toàn trong
cùng transaction, kể cả khi worker gửi email đang tắt. Nếu chưa từng cấu hình
keyring hợp đồng, tạo thư mục riêng bền vững ngoài repo/webroot, đặt cạnh storage.
Chạy đoạn dưới trong **PowerShell Windows do người dùng mở**, ngoài Codex, để
tránh AppData bị chuyển hướng trong ứng dụng đóng gói:

```powershell
$contractKeyRing = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Logistics\Contracts\keyring'
[void][IO.Directory]::CreateDirectory($contractKeyRing)
dotnet user-secrets set 'ContractEmail:KeyRingPath' $contractKeyRing --project src/Backend/Logistics.Api
dotnet user-secrets set 'ContractEmail:Enabled' 'false' --project src/Backend/Logistics.Api
```

Kiểm quyền đọc/ghi bằng file GUID `CreateNew` và dọn đúng probe như ví dụ storage.
Giữ ApplicationName hiện tại (mặc định `Logistics.Contracts`) và khóa đã tạo; nếu
đã có job/keyring cũ thì không đổi thư mục hoặc tạo lại khóa để chữa lỗi. Đoạn lệnh
trên chỉ dành cho setup lần đầu; khi chuyển chỗ, phải sao chép nguyên khóa, kiểm tra hash và
giải mã qua thư mục mới trước khi cập nhật đường dẫn; giữ bản cũ dự phòng.
Đây là keyring của `ContractEmail`, không phải cấu hình `QuotationDelivery`; cấu hình
keyring báo giá không tự điền sang hợp đồng. Các purpose/ApplicationName tách payload,
nhưng hướng dẫn local dùng hai thư mục riêng, không chuyển khóa báo giá.
Mặc định lease 120s, timeout SMTP 60s, poll 5s là hợp lệ; giữ lease lớn hơn timeout.
Không bật worker để chữa lỗi keyring: khi Enabled=false, ký vẫn tạo job PENDING
nhưng worker không claim/gửi hoặc gọi payment adapter. Việc bật gửi/link thanh toán
cần hoàn tất tích hợp và kiểm tra hàng đợi trong task riêng.

HTTPS, auth, RowVersion, loại khách,
địa chỉ/điều khoản và trạng thái hợp đồng vẫn phải hợp lệ; storage không thay các
điều kiện nghiệp vụ đó. Export chỉ cho nháp hiện hành chưa freeze; upload bằng
chứng chỉ sau khi đã có bản PDF cố định ở trạng thái chờ ký.

Sau khi đổi User Secrets/storage/font, dừng API bằng Ctrl+C và chạy lại bằng lệnh
bình thường bên dưới. WPF bị khóa do kết quả chưa rõ: bấm **Tải lại trạng thái**
sau khi API đã lên, hoặc đóng/mở lại chi tiết hợp đồng, kiểm tra trạng thái và
danh sách tài liệu trước khi bấm xuất lại. Không tự suy ra lần trước đã thành công.

## Chạy hằng ngày

Terminal 1:

```powershell
dotnet run --project src/Backend/Logistics.Api
```

Terminal 2:

```powershell
dotnet run --project src/Frontend/Logistics.Admin.Wpf
```

Nếu cần Driver Web, chạy ở terminal riêng:

```powershell
dotnet run --project src/Frontend/Logistics.Driver.Web
```

Visual Studio: chọn profile **https** cho API, chạy API trước rồi WPF. Không cần
script Start-QuotationEmailLocal/Start-QuotationWpfLocal hoặc biến môi trường test.

## Override theo môi trường

Các giá trị localhost trong JSON là mặc định local, không đóng cứng trong client.
WPF đọc biến có prefix `LOGISTICS_` theo cơ chế IConfiguration chuẩn. Ví dụ dùng
một API khác có base path (giữ dấu `/` cuối):

```powershell
$env:LOGISTICS_Api__BaseUrl = 'https://api.example.invalid/logistics/'
```

Driver Web dùng cấu hình ASP.NET Core chuẩn: biến `Api__BaseUrl` hoặc cấu hình
ngoài repo/User Secrets của đúng project Driver Web. Khi chạy local mặc định
không cần đặt hai biến này. Override WPF cũ LOGISTICS_LOG25_API_BASE_URL không còn
được sử dụng. Không đưa token/credential vào URL.

Đảm bảo không có API/WPF cũ đang chiếm port hoặc khóa file build. Cấu hình được đọc
khi khởi động; thay User Secrets/keyring cần restart API để tránh options/provider
đã cache. Sau khi sửa BaseUrl, restart/rebuild WPF.

Link email local dùng /quotation-response trên HTTPS7202; mở trên cùng máy chạy API.
Không dùng localhost của máy phát triển làm URL triển khai. Production cần HTTPS
domain thật, cấu hình secret/keyring riêng và migration có kiểm soát.

Deploy API/Driver Web trên Linux cần domain HTTPS và reverse proxy riêng, cùng
cấu hình forwarded headers/TLS/public URL phù hợp môi trường triển khai. Thay
PublicBaseUrl và Api:BaseUrl bằng URL thực, không dùng localhost của Windows.
Không bỏ kiểm chứng certificate hoặc dùng callback chấp nhận mọi certificate.
WPF vẫn là ứng dụng Windows. Task chuẩn hóa local này không triển khai Linux.
