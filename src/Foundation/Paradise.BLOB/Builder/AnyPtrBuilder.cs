using System;

namespace Paradise.BLOB;

public class AnyPtrBuilder<T> : Builder<BlobPtrAny> where T : unmanaged
{
    private IBuilder<T> _builder;

    public AnyPtrBuilder() => _builder = new ValueBuilder<T>();
    public AnyPtrBuilder(T value) => _builder = new ValueBuilder<T>(value);
    public AnyPtrBuilder(IBuilder<T> builder) => _builder = builder;

    public void SetValue(T value)
    {
        SetValue(new ValueBuilder<T>(value));
    }

    public void SetValue(IBuilder<T> valueBuilder)
    {
        _builder = valueBuilder;
    }

    protected override void BuildImpl(IBlobStream stream, ref BlobPtrAny data)
    {
        int start = stream.AlignPatchFor<T>().PatchPosition;
        data.Data.Offset = stream.PatchOffset() - data.GetFieldOffset(ref data.Data.Offset);
        stream.ToPatchPosition().WriteValue(_builder);
        stream.As<BlobPtrAny>(DataPosition).Data.Length = AnyPtrBuilder.PayloadEnd(_builder) - start;
    }
}

public class AnyPtrBuilder : Builder<BlobPtrAny>
{
    private IBuilder? _builder;

    public void SetValue<T>(T value) where T : unmanaged
    {
        SetValue(new ValueBuilder<T>(value));
    }

    public void SetValue<T>(IBuilder<T> valueBuilder) where T : unmanaged
    {
        _builder = valueBuilder;
    }

    public void SetValue(IBuilder valueBuilder)
    {
        _builder = valueBuilder;
    }

    protected override void BuildImpl(IBlobStream stream, ref BlobPtrAny data)
    {
        IBuilder builder = _builder ?? throw new InvalidOperationException("Pointer target must be set before building.");
        int start = stream.AlignPatchTo(builder.ValueAlignment).PatchPosition;
        data.Data.Offset = stream.PatchOffset() - data.GetFieldOffset(ref data.Data.Offset);
        stream.ToPatchPosition().WriteValue(builder);
        stream.As<BlobPtrAny>(DataPosition).Data.Length = PayloadEnd(builder) - start;
    }

    /// <summary>Where a built pointer target ends: after its own bytes, or after its child payloads where it has any.</summary>
    /// <remarks>
    /// The stream pads every write's end to its alignment, so the patch position after a 1-byte value is 4 bytes on
    /// under the default alignment; measured from there, a pointer's length would not match the value it holds.
    /// A value with child payloads ends after them, padding included, as <see cref="BlobArrayAny.GetSize"/> counts an
    /// item. An <see cref="AnyValueBuilder"/> writes its bytes into the patch region itself, so a patch region that
    /// begins inside the value's own bytes is the value, not children.
    /// </remarks>
    internal static int PayloadEnd(IBuilder builder)
    {
        int dataEnd = builder.DataPosition + builder.DataSize;
        bool hasChildren = builder.PatchSize > 0 && builder.PatchPosition >= dataEnd;
        return hasChildren ? builder.PatchPosition + builder.PatchSize : dataEnd;
    }
}
