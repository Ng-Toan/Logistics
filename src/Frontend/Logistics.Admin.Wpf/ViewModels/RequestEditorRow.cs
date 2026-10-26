using System.Collections;
using System.ComponentModel;

namespace Logistics.Admin.Wpf.ViewModels;

// Field errors belong to the form session and never enter a DTO or dirty-state snapshot.
public abstract class RequestEditorRow : BaseViewModel, INotifyDataErrorInfo
{
    public string ImportOrigin { get; init; } = "";
    public string ImportCode { get => field; set => SetProperty(ref field, value); } = "";
    private readonly Dictionary<string,List<string>> _errors = [];
    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;
    public bool HasErrors => _errors.Count > 0;
    public IEnumerable GetErrors(string? propertyName) => propertyName is null
        ? _errors.Values.SelectMany(e => e).ToArray() : _errors.GetValueOrDefault(propertyName)?.ToArray() ?? [];
    protected RequestEditorRow()
    {
        PropertyChanged += (_,e) =>
        {
            if (e.PropertyName is { } name && _errors.Remove(name))
            { ErrorsChanged?.Invoke(this,new(name)); OnPropertyChanged(nameof(HasErrors)); }
        };
    }
    public void AddError(string field,string message)
    {
        if (!_errors.TryGetValue(field,out var messages)) _errors[field] = messages = [];
        if (!messages.Contains(message)) messages.Add(message);
        ErrorsChanged?.Invoke(this,new(field)); OnPropertyChanged(nameof(HasErrors));
    }
    public void ClearErrors()
    {
        var keys = _errors.Keys.ToArray(); _errors.Clear();
        foreach(var key in keys) ErrorsChanged?.Invoke(this,new(key));
        OnPropertyChanged(nameof(HasErrors));
    }
}
