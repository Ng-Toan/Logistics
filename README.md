# Logistics Delivery Coordination System

Hệ thống điều phối giao hàng hỗ trợ quản lý yêu cầu vận chuyển, báo giá, hợp đồng, thanh toán, phân công tài xế và theo dõi chuyến theo thời gian thực.

## Thành phần hệ thống

- **Admin Desktop:** ứng dụng WPF dành cho nhân viên điều phối.
- **Driver Web:** website responsive dành cho tài xế.
- **Backend API:** xử lý nghiệp vụ và cung cấp dữ liệu cho Admin/Driver.
- **Database:** PostgreSQL lưu trữ dữ liệu hệ thống.

## Công nghệ sử dụng

- .NET 10
- C#
- WPF
- ASP.NET Core MVC
- ASP.NET Core Web API
- Entity Framework Core
- PostgreSQL
- SignalR
- GitHub Actions
- Docker
- Jira

## Nghiệp vụ chính

- Quản lý khách hàng và xác minh email.
- Tiếp nhận yêu cầu vận chuyển.
- Tạo báo giá và hợp đồng.
- Thanh toán đặt cọc và phần còn lại.
- Tạo chuyến từ yêu cầu đã được duyệt.
- Phân công tài xế theo lịch làm việc và tải trọng.
- Theo dõi vị trí và tiến độ chuyến.
- Xử lý sự cố và giao hàng thất bại.
- Tính lương tài xế theo quãng đường.
- Dashboard và báo cáo doanh thu, chi phí, lợi nhuận.

> Quy tắc hiện tại: một yêu cầu vận chuyển tương ứng với một chuyến.  
> Một yêu cầu có thể có nhiều lô hàng, nhiều điểm lấy và nhiều điểm giao.

## Cấu trúc repository

```text
Logistics/
├── .github/
│   ├── workflows/              # GitHub Actions CI
│   └── PULL_REQUEST_TEMPLATE.md
├── database/                   # Script và tài liệu database
├── deploy/                     # Cấu hình triển khai
├── docs/                       # Tài liệu dự án
├── src/
│   ├── Backend/                # Backend API và nghiệp vụ
│   └── Frontend/
│       ├── Logistics.Admin.Wpf # Admin Desktop
│       └── ...                 # Driver Web
├── tests/                      # Unit test và integration test
├── Logistics.sln
└── global.json
```

## Yêu cầu môi trường

Trước khi chạy dự án, cần cài đặt:

- Visual Studio hỗ trợ .NET Desktop Development.
- .NET SDK 10.
- PostgreSQL.
- Git.

Kiểm tra .NET SDK:

```bash
dotnet --version
```

## Clone repository

```bash
git clone https://github.com/Ng-Toan/Logistics.git
cd Logistics
git switch develop
dotnet restore
```

## Build solution

```bash
dotnet build Logistics.sln
```

## Chạy Admin Desktop

```bash
dotnet run --project src/Frontend/Logistics.Admin.Wpf/Logistics.Admin.Wpf.csproj
```

Hoặc mở `Logistics.sln` bằng Visual Studio, đặt `Logistics.Admin.Wpf` làm Startup Project và nhấn `F5`.

## Quy trình Git

Không push trực tiếp vào `main` hoặc `develop`.

Tạo branch mới từ `develop`:

```bash
git switch develop
git pull origin develop
git switch -c feature/LOG-XX-ten-chuc-nang
```

Sau khi hoàn thành:

```bash
git add .
git commit -m "feat(module): mô tả thay đổi"
git push -u origin feature/LOG-XX-ten-chuc-nang
```

Sau đó tạo Pull Request:

```text
feature/LOG-XX-ten-chuc-nang → develop
```

## Quy ước branch

| Loại | Cấu trúc | Ví dụ |
|---|---|---|
| Feature | `feature/LOG-XX-ten` | `feature/LOG-12-driver-management` |
| Bug fix | `fix/LOG-XX-ten` | `fix/LOG-15-driver-filter` |
| Tài liệu | `docs/LOG-XX-ten` | `docs/LOG-06-update-readme` |
| Cấu hình | `chore/LOG-XX-ten` | `chore/LOG-05-add-pr-template` |

## Quy ước commit

```text
feat: thêm chức năng
fix: sửa lỗi
docs: cập nhật tài liệu
test: thêm hoặc sửa test
refactor: cải tiến code
chore: cập nhật cấu hình
ci: cập nhật CI/CD
```

Ví dụ:

```text
feat(driver): add driver availability management
fix(dispatch): validate driver work schedule
docs: update project README
```

## CI/CD

GitHub Actions tự động thực hiện:

1. Restore package.
2. Build toàn bộ solution.
3. Chạy automated tests.

Workflow chạy khi mở Pull Request vào `develop` hoặc `main`.

## Bảo mật

Không commit các thông tin sau:

- Database password.
- Connection string thật.
- SMTP/Brevo API key.
- VNPAY secret.
- Google Maps/Routes API key.
- JWT secret.

Không commit các thư mục/file tạm:

```text
.vs/
bin/
obj/
*.user
*.suo
```

## Thành viên

| Thành viên | Vai trò | Phụ trách |
|---|---|---|
| Thành viên 1 | Nhóm trưởng | Review, tích hợp hệ thống |
| Thành viên 2 | Thành viên | Chưa cập nhật |
| Thành viên 3 | Thành viên | Chưa cập nhật |
| Thành viên 4 | Thành viên | Chưa cập nhật |

## Trạng thái dự án

Dự án đang trong giai đoạn phát triển.