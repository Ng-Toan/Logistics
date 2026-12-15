using Logistics.Application.Abstractions.Email;
using Logistics.Application.Common.Exceptions;
using Logistics.Contracts.Customers;
using Logistics.Infrastructure.Customers;
using Logistics.Infrastructure.Persistence;
using Logistics.Infrastructure.Persistence.Migrations;
using Logistics.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Logistics.IntegrationTests.Customers;

[Collection(Logistics.IntegrationTests.Support.PostgreSqlCollection.Name)]
public sealed class CustomerPhonePostgreSqlTests
{
 private sealed class NoMail:IEmailSender
 {public Task SendAsync(string recipientEmail,string subject,string htmlBody,CancellationToken cancellationToken=default)=>throw new InvalidOperationException("No SMTP permitted.");}
 [DbUpFact]public async Task Legacy_phone_survives_other_edits_but_changed_phone_must_validate_before_any_write()
 {
  using var owned=new DatabaseMigrationTests.OwnedDatabase("test_log25_");owned.Run(new MigrationCatalog(),MigrationOperation.Bootstrap);
  await using var db=new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql(owned.ConnectionString).Options);
  var service=new CustomerService(db,new CustomerVerificationTokenGenerator(),Options.Create(new CustomerEmailVerificationOptions()),TimeProvider.System,new NoMail());
  await Assert.ThrowsAsync<ValidationException>(()=>service.CreateAsync(new(){CustomerName="No partial write",CustomerType="INDIVIDUAL",Phone="bad",Email="bad@example.invalid"}));
  Assert.Empty(await db.Customers.ToArrayAsync());
  var c=await service.CreateAsync(new(){CustomerName="Synthetic customer",CustomerType="INDIVIDUAL",Phone=" 0909998888 ",Email="synthetic@example.invalid"});
  Assert.Equal("0909998888",c.Phone);
  await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE public.customers SET phone='+84901234567' WHERE customer_id={c.Id}");db.ChangeTracker.Clear();
  c=await service.GetByIdAsync(c.Id);Assert.Equal("+84901234567",c.Phone);
  UpdateCustomerRequest Input(string phone,string name)=>new(){CustomerName=name,CustomerType=c.CustomerType,Phone=phone,TaxCode=c.TaxCode,Email=c.Email,RowVersion=c.RowVersion};
  c=await service.UpdateAsync(c.Id,Input(c.Phone,"Other field changed"));Assert.Equal("+84901234567",c.Phone);
  Assert.Contains(await service.GetListAsync(),row=>row.Id==c.Id&&row.Phone==c.Phone);
  var token=new CustomerVerificationTokenGenerator().Generate();var now=DateTimeOffset.UtcNow;
  db.CustomerEmailVerificationTokens.Add(new(){CustomerId=c.Id,Email=c.Email,TokenHash=token.TokenHash,CreatedAt=now,ExpiresAt=now.AddHours(1)});await db.SaveChangesAsync();db.ChangeTracker.Clear();
  Assert.Equal(CustomerEmailVerificationResult.Verified,await service.ProcessEmailVerificationAsync(new(){Token=token.Token,Decision="ACCEPT"}));db.ChangeTracker.Clear();
  c=await service.GetByIdAsync(c.Id);Assert.Equal("+84901234567",c.Phone);
  await service.DeactivateAsync(c.Id,c.RowVersion);db.ChangeTracker.Clear();c=await service.GetByIdAsync(c.Id);Assert.False(c.IsActive);Assert.Equal("+84901234567",c.Phone);
  await Assert.ThrowsAsync<ValidationException>(()=>service.UpdateAsync(c.Id,Input("+85901234567","Must not persist")));db.ChangeTracker.Clear();
  var after=await service.GetByIdAsync(c.Id);Assert.Equal(c.CustomerName,after.CustomerName);Assert.Equal(c.RowVersion,after.RowVersion);
  c=await service.UpdateAsync(c.Id,Input(" 0909998888 ",c.CustomerName));Assert.Equal("0909998888",c.Phone);
 }
}
