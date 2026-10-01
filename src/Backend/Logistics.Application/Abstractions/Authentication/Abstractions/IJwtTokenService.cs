using Logistics.Application.Authentication.Models;
using Logistics.Domain.Entities;

namespace Logistics.Application.Authentication.Abstractions;

public interface IJwtTokenService
{
    GeneratedAccessToken CreateAccessToken(
        Account account,
        bool passwordChangeOnly = false);
}