namespace YequToolCollection.Contracts.Ipc;

public sealed record Activation(string Kind, string? ModuleId = null, string? Command = null);
public sealed record StartMenuRequest(string Kind, string? Path = null);
public sealed record ModulePause(string ModuleId, bool Paused);
