using Besm6.Android.Mvvm;

namespace Besm6.Android.ViewModels;

/// <summary>One row of the Android OS job queue bound in the launch/queue popup.</summary>
public sealed record OsQueueItem(
    string JobId,
    string DisplayName,
    string StatusText,
    string? Error,
    bool CanRemove,
    RelayCommand<string> RemoveCommand)
{
    public string ErrorText => string.IsNullOrWhiteSpace(Error) ? string.Empty : Error!;

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public bool IsActive => !CanRemove && StatusText is "Выполняется" or "Передано" or "Завершение вывода";
}
