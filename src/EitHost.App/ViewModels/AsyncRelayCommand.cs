using System.Windows.Input;

namespace EitHost.App.ViewModels;

public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> execute;
    private readonly Func<object?, bool>? canExecute;
    private bool isExecuting;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        this.execute = _ => execute();
        this.canExecute = canExecute is null ? null : _ => canExecute();
    }

    internal AsyncRelayCommand(Func<object?, Task> execute, Func<object?, bool> canExecute)
    {
        this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;
    internal event Action? ExecutionStateChanged;

    internal bool IsExecuting => isExecuting;

    public Task? ExecutionTask { get; private set; }

    public bool CanExecute(object? parameter)
    {
        return !isExecuting && (canExecute?.Invoke(parameter) ?? true);
    }

    public async void Execute(object? parameter)
    {
        await ExecuteAsync(parameter).ConfigureAwait(true);
    }

    public Task ExecuteAsync(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return Task.CompletedTask;
        }

        isExecuting = true;
        RaiseCanExecuteChanged();
        ExecutionTask = ExecuteCoreAsync(parameter);
        return ExecutionTask;
    }

    private async Task ExecuteCoreAsync(object? parameter)
    {
        try
        {
            ExecutionStateChanged?.Invoke();
            await execute(parameter).ConfigureAwait(true);
        }
        finally
        {
            isExecuting = false;
            RaiseCanExecuteChanged();
            ExecutionStateChanged?.Invoke();
        }
    }

    public void RaiseCanExecuteChanged()
    {
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
