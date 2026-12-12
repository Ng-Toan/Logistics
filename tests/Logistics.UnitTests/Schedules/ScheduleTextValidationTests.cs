using System.ComponentModel.DataAnnotations;
using Logistics.Contracts.Schedules;

namespace Logistics.UnitTests.Schedules;

public sealed class ScheduleTextValidationTests
{
    [Theory]
    [InlineData(null,false)][InlineData("",false)][InlineData("123123",false)][InlineData("---",false)]
    [InlineData("Nghỉ lễ 30/4",true)][InlineData("Điều chỉnh ca",true)][InlineData("Lý do\0sai",false)]
    public void Required_schedule_text_must_contain_letters(string? text,bool valid)
    {
        Assert.Equal(valid,ScheduleTextValidation.ReasonError(text,true) is null);
        Assert.Equal(valid,ScheduleTextValidation.HolidayNameError(text) is null);
    }

    [Theory][InlineData(500,true)][InlineData(501,false)]
    public void Schedule_text_preserves_500_character_limit(int length,bool valid)
        => Assert.Equal(valid,ScheduleTextValidation.ReasonError(new string('Á',length),true) is null);

    [Fact]public void Draft_reason_may_be_omitted_but_not_numeric()
    {
        Assert.Null(ScheduleTextValidation.ReasonError(null));
        Assert.Null(ScheduleTextValidation.ReasonError("   "));
        Assert.NotNull(ScheduleTextValidation.ReasonError("123123"));
    }

    [Fact]public void All_mutation_contracts_validate_supplied_reason()
    {
        var input=new WorkScheduleEntryInput(1,"SHIFT","MORNING",DateTimeOffset.MinValue,DateTimeOffset.MaxValue,null);
        object[] requests=[new AddWorkScheduleEntryRequest(input,"123"),new UpdateWorkScheduleEntryRequest(1,input,"123"),
            new DeleteWorkScheduleEntryRequest(1,"123"),new CreateScheduleDayOffRequest(new(2099,1,5),new(2099,1,5),1,false,"Nghỉ lễ","123")];
        foreach(var request in requests)
        {
            List<ValidationResult> errors=[];
            Assert.False(Validator.TryValidateObject(request,new ValidationContext(request),errors,true));
            Assert.Contains(errors,e=>e.MemberNames.Contains("Reason"));
        }
    }
}
