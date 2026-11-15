namespace Raven.Core.Downloads;

/// <summary>expand.exe failed to extract a file from a CAB. The message is plain English.</summary>
public sealed class CabExtractionException(string message) : Exception(message);
