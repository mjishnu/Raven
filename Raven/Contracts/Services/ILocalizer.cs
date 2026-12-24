namespace Raven.Contracts.Services;

public interface ILocalizer
{
    string Get(string key);
    string Format(string key, params object[] args);
}
