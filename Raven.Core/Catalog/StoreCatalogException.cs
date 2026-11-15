namespace Raven.Core.Catalog;

/// <summary>
/// A product lookup that succeeded but gave nothing usable. The message is plain English; network
/// and other failures keep their own exception types.
/// </summary>
public sealed class StoreCatalogException(string message) : Exception(message);
