using System.Text.RegularExpressions;
using Logistics.Application.Contracts;
using Logistics.Domain.Entities;
using Logistics.Domain.Enums;
using Logistics.Infrastructure.Persistence;
using Logistics.UnitTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
namespace Logistics.UnitTests.Contracts;

public sealed class ContractFoundationTests
{
 [Theory][InlineData(4000,true)][InlineData(4001,false)]
 public void Rejection_reason_limit_reports_the_reason_field(int length,bool allowed)
 {
  var errors=ContractLifecycleRules.ValidateRejection(new Contract{Status=ContractStatus.PendingConfirmation},1,new string('a',length));
  Assert.Equal(!allowed,errors.ContainsKey("Reason"));
 }
 [Fact] public void Missing_pointer_is_unknown_even_with_only_one_old_active_contract()
 {
  var r = ContractFoundationRules.Resolve(null, [new(9, ContractStatus.Active)]);
  Assert.Equal(CurrentContractState.NeedsReview, r.State); Assert.False(r.CanProceed);
 }
 [Fact] public void Explicit_current_does_not_hide_other_active_history()
 {
  Assert.False(ContractFoundationRules.Resolve(10, [new(10, ContractStatus.Draft), new(9, ContractStatus.Active)]).CanProceed);
  Assert.Equal(CurrentContractState.Resolved, ContractFoundationRules.Resolve(9, [new(9, ContractStatus.Active), new(10, ContractStatus.Draft)]).State);
  Assert.Equal(CurrentContractState.None, ContractFoundationRules.Resolve(null, []).State);
 }
 [Theory]
 [InlineData(typeof(CurrentContract), "current_contracts", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
 [InlineData(typeof(ContractSnapshot), "contract_snapshots", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
 [InlineData(typeof(ContractDocumentSet), "contract_document_sets", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
 [InlineData(typeof(ContractDocumentFile), "contract_document_files", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
 [InlineData(typeof(ContractSigningRecord), "contract_signing_records", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
 [InlineData(typeof(ContractPdfExport), "contract_pdf_exports", "20261029_120001_LOG-25_manual_quotation_and_contracts.sql")]
 public void Additive_model_columns_checks_and_composite_links_match_reviewed_ddl(Type type, string table, string file)
 {
  var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schema", file));
  var body = Regex.Match(sql, @"CREATE TABLE public\." + table + @" \((.*?)\r?\n\);", RegexOptions.Singleline).Groups[1].Value;
  Assert.NotEmpty(body); var items = SqlSchemaReference.SplitExpressions(body).ToList();
  var delta = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Schema",file));
  foreach(Match m in Regex.Matches(delta,@"ALTER TABLE public\."+table+@" ADD COLUMN (.*?);")) items.Add(m.Groups[1].Value);
  foreach(Match m in Regex.Matches(delta,@"ALTER TABLE public\."+table+@" ADD CONSTRAINT (\w+) CHECK \((.*?)\);")) items.Add("CONSTRAINT "+m.Groups[1].Value+" CHECK ("+m.Groups[2].Value+")");
  if(table=="contract_document_files") items.Add("CONSTRAINT uq_document_file_position UNIQUE (set_id, position)");
  using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql("Host=127.0.0.1;Database=model_only;Username=unused").Options);
  var e = db.GetService<IDesignTimeModel>().Model.FindEntityType(type)!;
  var columns = items.Select(x => Regex.Match(x, @"^(\w+) (bigint|integer|boolean|jsonb|varchar\(\d+\)|timestamptz)(?=\s|$)(.*)$", RegexOptions.Singleline)).Where(m => m.Success).ToDictionary(m => m.Groups[1].Value);
  Assert.Equal(columns.Keys.Order(), e.GetProperties().Select(x => x.GetColumnName()).Order());
  foreach(var p in e.GetProperties()) {
   var c = columns[p.GetColumnName()!];
   Assert.Equal(c.Groups[2].Value, SqlSchemaReference.NormalizeType(p.GetColumnType()!));
   Assert.Equal(!c.Value.Contains("NOT NULL") && !c.Value.Contains("PRIMARY KEY"), p.IsNullable);
  }
  var checks = items.Select(x => Regex.Match(x, @"^CONSTRAINT (\w+) CHECK \((.*)\)$", RegexOptions.Singleline)).Where(m => m.Success).ToDictionary(m => m.Groups[1].Value, m => SqlSchemaReference.NormalizeWhitespace(m.Groups[2].Value));
  Assert.Equal(checks.Keys.Order(), e.GetCheckConstraints().Select(x => x.Name).Order());
  foreach(var c in e.GetCheckConstraints()) Assert.Equal(checks[c.Name!], SqlSchemaReference.NormalizeWhitespace(c.Sql));
  Assert.Equal(columns.Values.Where(m=>m.Value.Contains("PRIMARY KEY")).Select(m=>m.Groups[1].Value), e.FindPrimaryKey()!.Properties.Select(x=>x.GetColumnName()));
  var unique = items.Select(x=>Regex.Match(x,@"^CONSTRAINT (\w+) UNIQUE \((.*?)\)$")).Where(m=>m.Success).ToDictionary(m=>m.Groups[1].Value,m=>SqlSchemaReference.SplitExpressions(m.Groups[2].Value));
  var actualUnique = e.GetIndexes().Where(x=>x.IsUnique).Select(x=>(Name:x.GetDatabaseName()!,Columns:x.Properties.Select(p=>p.GetColumnName()!).ToArray()))
   .Concat(e.GetKeys().Where(x=>!x.IsPrimaryKey()).Select(x=>(Name:x.GetName()!,Columns:x.Properties.Select(p=>p.GetColumnName()!).ToArray()))).ToDictionary(x=>x.Name,x=>x.Columns);
  Assert.Equal(unique.Keys.Order(),actualUnique.Keys.Order());
  foreach(var key in unique) Assert.Equal(key.Value,actualUnique[key.Key]);
  var fks = items.Select(x => Regex.Match(x, @"^CONSTRAINT (\w+) FOREIGN KEY \((.*?)\) REFERENCES public\.(\w+)\((.*?)\) ON DELETE RESTRICT$")).Where(m => m.Success).ToDictionary(m => m.Groups[1].Value);
  Assert.Equal(fks.Keys.Order(), e.GetForeignKeys().Select(x => x.GetConstraintName()).Order());
  foreach(var fk in e.GetForeignKeys()) {
   var m = fks[fk.GetConstraintName()!];
   Assert.Equal(SqlSchemaReference.SplitExpressions(m.Groups[2].Value), fk.Properties.Select(x => x.GetColumnName()));
   Assert.Equal(m.Groups[3].Value, fk.PrincipalEntityType.GetTableName());
   Assert.Equal(SqlSchemaReference.SplitExpressions(m.Groups[4].Value), fk.PrincipalKey.Properties.Select(x => x.GetColumnName()));
   Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
  }
 }
 [Fact] public void Multiple_contract_versions_can_track_same_quote_without_changing_payment_identity()
 {
  using var db = new LogisticsDbContext(new DbContextOptionsBuilder<LogisticsDbContext>().UseNpgsql("Host=127.0.0.1;Database=model_only;Username=unused").Options);
  var q = new Quotation { Id = 1 }; db.Attach(q);
  db.Add(new Contract { Id = 10, RequestId = 1, QuotationId = 1, Quotation = q, VersionNumber = 1 });
  db.Add(new Contract { Id = 11, RequestId = 1, QuotationId = 1, Quotation = q, VersionNumber = 2 });
  db.ChangeTracker.DetectChanges();
  Assert.Equal(2, db.ChangeTracker.Entries<Contract>().Count());
  var payment = db.Model.FindEntityType(typeof(PaymentTransaction))!.GetForeignKeys().Single(x => x.PrincipalEntityType.ClrType == typeof(Contract));
  Assert.Equal(new[] { "Id" }, payment.PrincipalKey.Properties.Select(x => x.Name));
 }
}
