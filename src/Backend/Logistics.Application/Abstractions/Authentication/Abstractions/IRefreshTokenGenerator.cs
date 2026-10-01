namespace Logistics.Application.Authentication.Abstractions;

public interface IRefreshTokenGenerator
{
    string GenerateToken();

    string ComputeHash(string token);
}