using Logistics.Infrastructure.Email;
using Microsoft.Extensions.Options;

namespace Logistics.UnitTests.Quotations;

public sealed class SmtpConfigurationIsolationTests
{
    private sealed class InvalidOptions : IOptions<SmtpOptions>
    {
        public int Reads;
        public SmtpOptions Value
        {
            get { Reads++; throw new OptionsValidationException("", typeof(SmtpOptions), ["Synthetic missing SMTP configuration"]); }
        }
    }
    [Fact]
    public async Task Invalid_smtp_does_not_break_service_resolution_but_is_validated_before_transport()
    {
        var options = new InvalidOptions();
        var sender = new SmtpEmailSender(options);
        Assert.Equal(0, options.Reads);
        await Assert.ThrowsAsync<OptionsValidationException>(() => sender.SendAsync("test@example.invalid", "synthetic", "synthetic"));
        Assert.Equal(1, options.Reads);
    }
}
