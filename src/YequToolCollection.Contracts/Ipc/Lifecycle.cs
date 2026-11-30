namespace YequToolCollection.Contracts.Ipc;

public sealed record Hello(string Role, uint ProcessId);
public sealed record HelloAccepted(uint ProcessId, string ProfileDirectory);
public sealed record Ready(bool StartMenuAvailable);
public sealed record ProtocolError(string Message);
