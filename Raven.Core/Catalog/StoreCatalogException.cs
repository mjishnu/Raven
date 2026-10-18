namespace Raven.Core.Catalog;

public enum StoreCatalogFailure
{
    /// <summary>The catalog has no packages for the product.</summary>
    NoPackages,

    /// <summary>None of the product's packages fits this device.</summary>
    NoSuitablePackage,
}

/// <summary>
/// A product lookup that succeeded but gave nothing usable. The message is plain English; network
/// and other failures keep their own exception types.
/// </summary>
public sealed class StoreCatalogException(StoreCatalogFailure failure, string message) : Exception(message)
{
    public StoreCatalogFailure Failure { get; } = failure;
}
