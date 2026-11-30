using System;

namespace Paradise.BLOB;

public unsafe class PtrBuilderWithNewValue<TValue, TPtr> : Builder<TPtr>
    where TValue : unmanaged
    where TPtr : unmanaged
{
    private readonly IBuilder<TValue> _builder;
    public IBuilder<TValue> ValueBuilder => _builder;

    static PtrBuilderWithNewValue()
    {
        // TPtr must store a single relative offset, matching BlobPtr's layout.
        if (sizeof(TPtr) != sizeof(int))
            throw new ArgumentException($"{nameof(TPtr)} must has and only has an int `Offset` field");
    }

    public PtrBuilderWithNewValue() => _builder = new ValueBuilder<TValue>();
    public PtrBuilderWithNewValue(TValue value) => _builder = new ValueBuilder<TValue>(value);
    public PtrBuilderWithNewValue(IBuilder<TValue> builder) => _builder = builder;

    protected override void BuildImpl(IBlobStream stream, ref TPtr data)
    {
        stream.AlignPatchFor<TValue>().WritePatchOffset().ToPatchPosition().WriteValue(_builder);
    }
}

public class PtrBuilderWithNewValue<T> : PtrBuilderWithNewValue<T, BlobPtr<T>> where T : unmanaged
{
    public PtrBuilderWithNewValue() {}
    public PtrBuilderWithNewValue(T value) : base(value) {}
    public PtrBuilderWithNewValue(IBuilder<T> builder) : base(builder) {}
}
