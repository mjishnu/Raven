namespace Raven.Contracts.Services;

public interface IUiDispatcher
{
    void RunOnUIThread(Action action);
}
