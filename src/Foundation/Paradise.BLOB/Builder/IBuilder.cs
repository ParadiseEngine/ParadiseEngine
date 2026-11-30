
namespace Paradise.BLOB;

public interface IBuilder
{
    /// <summary>Writes the builder value to the blob stream.</summary>
    void Build(IBlobStream stream);

    public int DataPosition { get; }
    public int DataSize { get; }
    
    public int PatchPosition { get; }
    public int PatchSize { get; }

    /// <summary>The alignment the built value's start needs; a parent aligns to it before recording the value's offset.</summary>
    public int ValueAlignment => 1;
}

public interface IBuilder<T> : IBuilder where T : unmanaged {}

public abstract class Builder<T> : IBuilder<T> where T : unmanaged
{
    public int DataAlignment { get; set; } = 0;
    public int PatchAlignment { get; set; } = 0;
    
    public int DataPosition { get; private set; }
    public int DataSize { get; private set; }
    
    public int PatchPosition { get; private set; }
    public int PatchSize { get; private set; }

    public int ValueAlignment => Utilities.AlignOf<T>();

    public virtual unsafe void Build(IBlobStream stream)
    {
        DataPosition = stream.Position;
        DataSize = sizeof(T);
        ref var data = ref stream.EnsureDataAs<T>(stream.GetAlignment(DataAlignment));
        PatchPosition = stream.PatchPosition;
        BuildImpl(stream, ref data);
        if (PatchPosition != stream.PatchPosition) stream.AlignPatch(stream.GetAlignment(PatchAlignment));
        PatchSize = stream.PatchPosition - PatchPosition;
    }

    /// <summary>Writes the value and its child payloads to the stream.</summary>
    /// <remarks>
    /// The data reference points into the current stream buffer. After an operation that can
    /// grow the stream, reacquire it with stream.As&lt;T&gt;(DataPosition) before reading or writing it.
    /// </remarks>
    protected abstract void BuildImpl(IBlobStream stream, ref T data);
}
