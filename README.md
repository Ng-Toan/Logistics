# Logistics Delivery Coordination System

Hệ thống điều phối giao hàng hỗ trợ quản lý yêu cầu vận chuyển, báo giá, hợp đồng, thanh toán, phân công tài xế và theo dõi chuyến theo thời gian thực.

Thành viên mới trên Windows: bắt đầu tại [Windows quickstart](docs/development/windows-quickstart.md),
sau đó xem [cấu hình local chi tiết](docs/development/local-development.md).

## Thành phần hệ thống

- **Admin Desktop:** ứng dụng WPF dành cho quản trị viên và điều phối.
- **Driver Web:** website responsive dành cho tài xế.
- **Backend API:** xử lý nghiệp vụ, xác thực và cung cấp dữ liệu cho Admin/Driver.
- **Database:** PostgreSQL lưu trữ dữ liệu hệ thống, chạy bằng Docker trong môi trường phát triển.

## Công nghệ sử dụng

- .NET 10 và C#.
- WPF cho Admin Desktop.
- ASP.NET Core MVC cho Driver Web.
- ASP.NET Core Web API cho Backend.
- Entity Framework Core và PostgreSQL.
- JWT cho xác thực và phân quyền.
- SignalR cho các chức năng thời gian thực.
- Docker, GitHub Actions và Jira.

## Nghiệp vụ chính

- Quản lý khách hàng, nhà cung cấp và xác minh email.
- Tiếp nhận yêu cầu vận chuyển.
- Tạo báo giá và hợp đồng.
- Thanh toán đặt cọc và phần còn lại.
- Tạo chuyến từ yêu cầu đủ điều kiện.
- Quản lý tài xế, phương tiện, lịch làm việc và phân công chuyến.
- Theo dõi vị trí GPS và tiến độ lấy/giao hàng.
- Xử lý sự cố, hàng chưa lấy được và hàng giao không thành công.
- Tạo yêu cầu/chuyến bổ sung không thu phí theo nghiệp vụ đã thống nhất.
- Tính lương tài xế theo quãng đường.
- Dashboard và báo cáo doanh thu, chi phí, lợi nhuận.

> Một yêu cầu vận chuyển được gắn với tối đa một chuyến. Một yêu cầu có thể có nhiều lô hàng, nhiều điểm lấy và nhiều điểm giao. Chi tiết nghiệp vụ được quản lý trong tài liệu nghiệp vụ của nhóm; README cung cấp thông tin tổng quan và hướng dẫn làm việc.

## Cấu trúc repository

| Đường dẫn | Mục đích |
|---|---|
| `.github/workflows/` | Workflow GitHub Actions |
| `.github/PULL_REQUEST_TEMPLATE.md` | Mẫu mô tả Pull Request |
| `database/reference/logistics_schema_reference.sql` | Schema SQL tham chiếu và khởi tạo database mới |
| `database/scripts/` | Các script database theo từng thay đổi |
| `deploy/docker/compose.yml` | Cấu hình PostgreSQL và OSRM Docker |
| `deploy/docker/.env.example` | Mẫu biến môi trường Docker |
| `docs/` | Tài liệu dự án và hướng dẫn phát triển |
| `src/Backend/Logistics.Domain/` | Entity, enum và các khái niệm nghiệp vụ |
| `src/Backend/Logistics.Application/` | Hợp đồng dịch vụ, các abstraction và xử lý ở tầng ứng dụng |
| `src/Backend/Logistics.Contracts/` | DTO request/response dùng để trao đổi dữ liệu |
| `src/Backend/Logistics.Infrastructure/` | EF mapping, truy cập database và tích hợp dịch vụ; hiện có triển khai Authentication |
| `src/Backend/Logistics.Api/` | Controller, cấu hình API, xác thực và phân quyền |
| `src/Frontend/Logistics.Admin.Wpf/` | Admin Desktop: Views, ViewModels và dịch vụ gọi API |
| `src/Frontend/Logistics.Driver.Web/` | Driver Web |
| `tests/` | Các project kiểm thử |
| `Logistics.sln` | Solution của dự án |
| `global.json` | Cấu hình phiên bản .NET SDK |

## Yêu cầu môi trường

- Windows để chạy Admin Desktop WPF.
- Visual Studio có workload **.NET Desktop Development** và **ASP.NET and web development**.
- .NET SDK theo `global.json` của repository.
- Docker Desktop đang chạy để sử dụng PostgreSQL container.
- Git.
- pgAdmin để kiểm tra database và Postman để kiểm thử API nếu cần.

Không bắt buộc cài PostgreSQL riêng trên máy nếu sử dụng database Docker của dự án.

Kiểm tra công cụ:

```powershell
dotnet --version
git --version
docker compose version
```

## Clone repository

```powershell
git clone https://github.com/Ng-Toan/Logistics.git
cd Logistics
git switch develop
dotnet restore
```

Các lệnh bên dưới được chạy từ thư mục gốc repository.

## Khởi động database Docker

Tạo cấu hình local một lần từ file mẫu. Không ghi đè `.env` đã có:

```powershell
if (-not (Test-Path deploy/docker/.env)) {
    Copy-Item deploy/docker/.env.example deploy/docker/.env
}
```

Mở `deploy/docker/.env` và điền các biến `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_PORT` theo cấu hình phát triển của nhóm. Mật khẩu này là mật khẩu database trong container, không bắt buộc giống PostgreSQL đã cài riêng trên máy.

```powershell
docker compose --env-file deploy/docker/.env -f deploy/docker/compose.yml up -d postgres
docker compose --env-file deploy/docker/.env -f deploy/docker/compose.yml ps
```

Xem log nếu khởi tạo gặp lỗi:

```powershell
docker compose --env-file deploy/docker/.env -f deploy/docker/compose.yml logs --tail 100 postgres
```

Lưu ý:

- Mỗi thành viên có database Docker local riêng, dùng chung schema được quản lý trong repository.
- Compose mount schema tham chiếu vào `/docker-entrypoint-initdb.d/01-schema.sql`. Script khởi tạo chỉ chạy khi volume database chưa có dữ liệu.
- Pull SQL mới hoặc khởi động lại container không tự cập nhật schema trong volume đang tồn tại. Database đã khởi tạo cần áp dụng script cập nhật theo hướng dẫn của nhóm.
- Không tự xóa volume hoặc chạy `down -v`: thao tác này xóa dữ liệu database Docker. Cần backup và xác nhận trước khi reset.
- Trạng thái `healthy` cho biết PostgreSQL sẵn sàng kết nối; vẫn cần kiểm tra schema và khả năng chạy API.
- Khi xuất SQL để khởi tạo Docker, dùng định dạng Plain, chỉ schema, không kèm owner hoặc privileges phụ thuộc tài khoản PostgreSQL trên máy người xuất.

## Cấu hình Backend và kết nối API

Trước khi chạy Backend, cấu hình connection string đến database Docker và JWT theo code cấu hình hiện tại cùng tài liệu `docs/development/authentication.md`.

- API chạy trên máy kết nối database qua `localhost` và cổng `POSTGRES_PORT` trong `.env`.
- Cổng PostgreSQL bên trong container là `5432`; cổng truy cập từ máy được cấu hình riêng trong `.env`.
- Connection string của API phải khớp tên database, username, password và cổng Docker.
- `Jwt:SigningKey` là khóa ký token, cần ít nhất 32 ký tự và được lưu bằng User Secrets hoặc biến môi trường, không đưa vào Git.
- File `.env` của Docker không tự trở thành cấu hình cho API chạy bằng `dotnet run`.
- Cấu hình local thường chỉ cần thiết lập một lần; cập nhật khi giá trị hoặc môi trường thay đổi.

Không đưa signing key vào frontend hoặc Postman. Postman sử dụng token do API login trả về.

## Build và kiểm thử

```powershell
dotnet build Logistics.sln
dotnet test Logistics.sln
git diff --check
```

Các bài kiểm thử cần database hoặc cấu hình riêng phải được chuẩn bị theo hướng dẫn của project test tương ứng. Kiểm thử API bằng Postman và thao tác trên giao diện để xác nhận luồng chức năng đã làm.

## Chạy ứng dụng

API, Admin WPF và Driver Web dùng chung API local **https://localhost:7202/**.
Đọc [thiết lập local một lần](docs/development/local-development.md) để chuẩn bị
chứng chỉ HTTPS, User Secrets và keyring gửi báo giá. Sau đó dùng các lệnh thông
thường bên dưới; không cần script trong workspace chat. API mặc định chọn profile
`https`; không chọn profile `http` khi chạy cùng WPF/Driver Web mặc định vì chuyển
hướng HTTP sang HTTPS làm mất Authorization của HttpClient.

**LOG-18 Map Test:** bắt đầu tại [hướng dẫn geospatial](docs/development/geospatial.md) để cấu hình OSRM, Photon, CARTO, boundary và chạy Admin → Tuyến đường → Map Test. Màn hình thử nghiệm hỗ trợ nhiều điểm lấy/giao, tuyến, từng chặng và đề xuất thứ tự; chưa lưu yêu cầu/chuyến hay triển khai GPS. [Báo cáo trước PR](docs/reviews/LOG-18_PRE_PR_REVIEW.md) ghi kết quả rà soát và phạm vi refresh phiên WPF dùng chung.

Khởi động database trước, sau đó chạy Backend:

```powershell
dotnet run --project src/Backend/Logistics.Api
```

Lấy URL API từ dòng `Now listening on:` trong terminal hoặc `Properties/launchSettings.json`. Cổng API khác cổng database. Kiểm tra endpoint `/health` trên URL API đang chạy.

Mở terminal khác để chạy Admin Desktop:

```powershell
dotnet run --project src/Frontend/Logistics.Admin.Wpf/Logistics.Admin.Wpf.csproj
```

Hoặc mở `Logistics.sln` bằng Visual Studio, đặt `Logistics.Admin.Wpf` làm Startup Project và nhấn `F5`. Cấu hình địa chỉ API của WPF phải khớp URL Backend đang chạy.

Chạy Driver Web khi làm chức năng tương ứng:

```powershell
dotnet run --project src/Frontend/Logistics.Driver.Web
```

## Quy trình làm chức năng và sử dụng Codex

Mỗi thành viên phụ trách đầy đủ Backend, Frontend, kết nối API và kiểm thử của chức năng được giao trên Jira.

Trước khi viết code:

1. Đọc bản tài liệu nghiệp vụ Logistics mới nhất do nhóm trưởng cung cấp.
2. Kiểm tra page/workflow tương ứng trên [Figma Logistics V2](https://www.figma.com/board/tarSc4NQgs3iPe6qLiiPVR/Logistics-V2).
3. Đọc README, hướng dẫn trong repository và kiểm tra code local, schema SQL, entity, enum, mapping, service, controller, DTO và giao diện có liên quan.
4. Xác định phạm vi task và tiêu chí hoàn thành trước khi triển khai. Nếu không truy cập được tài liệu hoặc Figma, yêu cầu cung cấp nội dung thay vì tự suy đoán workflow.
5. Tạo branch riêng từ `develop` theo quy trình Git bên dưới.

Quyền làm việc mặc định của Codex:

- Được đọc, chỉnh sửa code trong phạm vi task, build, chạy kiểm thử và xem `git status`/`git diff`.
- Không tự stage, commit, push, tạo/merge PR, đổi lịch sử Git hoặc xóa branch. Thành viên thực hiện các thao tác Git sau khi kiểm tra kết quả.
- Không tự thêm bảng/cột, đổi nghiệp vụ, xóa dữ liệu hoặc reset database ngoài phạm vi đã được giao. Thay đổi database phải có lý do, script và cách kiểm thử để nhóm trưởng xem xét.
- Khi hoàn thành, báo rõ file đã sửa, hành vi thay đổi, kết quả kiểm thử và hướng dẫn thành viên commit/push branch.

Khi thay đổi code, giữ cấu trúc và phong cách hiện có; tái sử dụng thành phần chung. Đối chiếu entity và EF mapping với schema SQL, không tự bỏ field hoặc đổi mã enum/trạng thái. Kiểm tra quyền ở Backend, không chỉ ẩn nút trên giao diện.

## Quy trình Git

Mỗi thành viên dùng tài khoản GitHub riêng. Không push trực tiếp vào `main` hoặc `develop`.

Kiểm tra thay đổi local trước khi chuyển branch. Khi working tree sạch, tạo branch mới từ `develop`:

```powershell
git status
git switch develop
git pull --ff-only origin develop
git switch -c feature/LOG-XX-ten-chuc-nang
```

Thay `LOG-XX` và tên chức năng bằng task Jira thực tế.

Sau khi hoàn thành và kiểm thử:

```powershell
git branch --show-current
git diff --check
git status
git diff
```

Stage các file thuộc task bằng `git add <duong-dan-file-hoac-thu-muc>`, hoặc chọn file trong Visual Studio. Kiểm tra nội dung đã stage rồi commit và push branch hiện tại:

```powershell
git diff --cached
git commit -m "feat(module): mô tả thay đổi"
git push -u origin HEAD
```

Tạo Pull Request từ branch chức năng vào **`develop`**. Điền PR template: mục đích, thay đổi chính, cách kiểm thử và thay đổi database/cấu hình nếu có. Nhờ nhóm trưởng review và chờ CI đạt trước khi merge.

Sau khi PR được merge, chuyển về `develop`, pull phiên bản mới và xóa branch chức năng đã hoàn thành nếu không còn cần. `main` được nhóm trưởng quản lý khi tích hợp bản ổn định.

## Quy ước branch

| Loại | Cấu trúc | Ví dụ |
|---|---|---|
| Feature | `feature/LOG-XX-ten` | `feature/LOG-16-authentication` |
| Bug fix | `fix/LOG-XX-ten` | `fix/LOG-16-login-validation` |
| Tài liệu | `docs/LOG-XX-ten` | `docs/LOG-XX-update-readme` |
| Cấu hình | `chore/LOG-XX-ten` | `chore/LOG-XX-update-database-schema` |

## Quy ước commit

```text
feat: thêm chức năng
fix: sửa lỗi
docs: cập nhật tài liệu
test: thêm hoặc sửa test
refactor: cải tiến code
chore: cập nhật cấu hình
ci: cập nhật workflow CI
```

Ví dụ:

```text
feat(auth): connect WPF login to API
fix(dispatch): validate driver work schedule
docs: update project README
```

## CI/CD

GitHub Actions được dùng để restore package, build solution và chạy automated tests theo cấu hình trong `.github/workflows/`. Kiểm tra kết quả tại tab **Actions** hoặc phần **Checks** của Pull Request.

CI chỉ chạy các bài kiểm thử đã được viết và cấu hình. Muốn kiểm tra một luồng nghiệp vụ tự động, cần có test tương ứng; CI không tự thao tác Postman hoặc giao diện. Build/test thành công không đồng nghĩa hệ thống đã được triển khai tự động.

## Bảo mật

Không commit:

- `deploy/docker/.env` và các file chứa secret local.
- Database password hoặc connection string chứa mật khẩu thật.
- SMTP/Brevo API key, VNPAY secret hoặc map API key bí mật.
- JWT signing key, access token, refresh token hoặc mật khẩu tài khoản thật.
- File backup database chứa dữ liệu nhạy cảm.

Chỉ commit file mẫu với placeholder; kiểm tra `.gitignore` và nội dung đã stage trước khi commit.

Không commit các thư mục/file tạm:

```text
.vs/
bin/
obj/
*.user
*.suo
```

## Thành viên

| Thành viên | Vai trò | Cách phối hợp |
|---|---|---|
| Toàn | Nhóm trưởng | Review, quản lý nghiệp vụ và tích hợp hệ thống |
| Khiêm | Thành viên | Thực hiện chức năng được giao trên Jira |
| Minh | Thành viên | Thực hiện chức năng được giao trên Jira |
| Tess | Thành viên | Thực hiện chức năng được giao trên Jira |

## Trạng thái dự án

Dự án đang phát triển theo các task Jira. Backend Authentication và giao diện đăng nhập WPF đã được kết nối API và kiểm thử. Schema database đã được cập nhật; các phần code liên quan cần tiếp tục đối chiếu entity, enum và EF mapping với phiên bản SQL đang sử dụng.

README là hướng dẫn tổng quan. Khi làm chức năng, sử dụng tài liệu nghiệp vụ mới nhất, workflow Figma và code thực tế trong branch hiện tại.
