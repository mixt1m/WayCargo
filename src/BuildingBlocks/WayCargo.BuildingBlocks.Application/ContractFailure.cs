namespace WayCargo.BuildingBlocks.Application;

public enum ReadMode { Snapshot, ForUpdate }

public sealed class ContractFailure : Exception
{
    public ContractFailure(string code, Guid? resourceId = null)
        : base(code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
        ResourceId = resourceId;
    }

    public string Code { get; }
    public Guid? ResourceId { get; }

    public Error ToError() => new(Code, ResourceId);
}
