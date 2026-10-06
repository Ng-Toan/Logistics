namespace Logistics.Contracts.Customers;

public enum CustomerEmailVerificationResult
{
	Verified,
	Declined,
	InvalidToken,
	ExpiredToken,
	AlreadyUsed,
	AlreadyVerified,
	CustomerInactive
}