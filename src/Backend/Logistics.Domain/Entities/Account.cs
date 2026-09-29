using Logistics.Domain.Enums;

namespace Logistics.Domain.Entities;

public class Account         //Ánh xạ với bảng accounts trong database
{
    public long Id { get; set; }

    public string Username { get; set; } = string.Empty;

    public string PasswordHash { get; set; } = string.Empty;

    public AccountRole Role { get; set; }

    public AccountStatus Status { get; set; } = AccountStatus.Active;

    public bool MustChangePassword { get; set; } = true;

    public DateTimeOffset? TemporaryPasswordExpiresAt { get; set; }

    public int FailedLoginCount { get; set; }

    public DateTimeOffset? LockoutEndAt { get; set; }

    public DateTimeOffset? PasswordChangedAt { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }

    public long RowVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Driver? Driver { get; set; }      //Navigation property trong EF Core giúp liên kết giữa các
                                             //thực thể Account và Driver. Nó cho phép truy cập thông tin tài xế liên quan đến tài khoản này. 

}