namespace Raven.Contracts.Services;

public interface IAppLifetime
{
    Task ExitAsync();
    Task RestartAsync();
}
