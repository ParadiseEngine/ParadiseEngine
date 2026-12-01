using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Paradise.BLOB.Test;

using BlobString = BlobString<UTF8Encoding>;
using BlobStringBuilder = StringBuilder<UTF8Encoding>;

public class TestBlobAlignment
{
    #pragma warning disable 169, 649

    struct ByteIntStruct
    {
        public byte ByteField;
        public int IntField;
    }

    struct ByteLongStruct
    {
        public byte ByteField;
        public long LongField;
    }

    struct MixedAlignmentStruct
    {
        public byte Byte1;
        public short Short1;
        public byte Byte2;
        public int Int1;
        public byte Byte3;
        public long Long1;
        public byte Byte4;
        public double Double1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct PackedStruct
    {
        public byte Byte1;
        public int Int1;
        public byte Byte2;
        public long Long1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct Pack2Struct
    {
        public byte Byte1;
        public int Int1;
        public short Short1;
        public long Long1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct Pack4Struct
    {
        public byte Byte1;
        public long Long1;
        public short Short1;
        public int Int1;
    }

    [Test]
    public void should_respect_natural_alignment_for_simple_types()
    {
        Assert.AreEqual(1, Utilities.AlignOf<byte>(), "byte should have 1-byte alignment");
        Assert.AreEqual(1, Utilities.AlignOf<sbyte>(), "sbyte should have 1-byte alignment");
        Assert.AreEqual(2, Utilities.AlignOf<short>(), "short should have 2-byte alignment");
        Assert.AreEqual(2, Utilities.AlignOf<ushort>(), "ushort should have 2-byte alignment");
        Assert.AreEqual(4, Utilities.AlignOf<int>(), "int should have 4-byte alignment");
        Assert.AreEqual(4, Utilities.AlignOf<uint>(), "uint should have 4-byte alignment");
        Assert.AreEqual(8, Utilities.AlignOf<long>(), "long should have 8-byte alignment");
        Assert.AreEqual(8, Utilities.AlignOf<ulong>(), "ulong should have 8-byte alignment");
        Assert.AreEqual(4, Utilities.AlignOf<float>(), "float should have 4-byte alignment");
        Assert.AreEqual(8, Utilities.AlignOf<double>(), "double should have 8-byte alignment");
    }

    [Test]
    public void should_respect_struct_alignment()
    {
        Assert.AreEqual(4, Utilities.AlignOf<ByteIntStruct>(), "ByteIntStruct should align to int (4 bytes)");
        Assert.AreEqual(8, Utilities.AlignOf<ByteLongStruct>(), "ByteLongStruct should align to long (8 bytes)");
        Assert.AreEqual(8, Utilities.AlignOf<MixedAlignmentStruct>(), "MixedAlignmentStruct should align to largest member (8 bytes)");
    }

    [Test]
    public void should_respect_packed_struct_alignment()
    {
        Assert.AreEqual(1, Utilities.AlignOf<PackedStruct>(), "Pack=1 struct should have 1-byte alignment");
        Assert.AreEqual(2, Utilities.AlignOf<Pack2Struct>(), "Pack=2 struct should have 2-byte alignment");
        Assert.AreEqual(4, Utilities.AlignOf<Pack4Struct>(), "Pack=4 struct should have 4-byte alignment");
    }

    [Test]
    public unsafe void should_build_blob_with_proper_alignment()
    {
        var builder = new ValueBuilder<MixedAlignmentStruct>();
        builder.Value.Byte1 = 1;
        builder.Value.Short1 = 256;
        builder.Value.Byte2 = 2;
        builder.Value.Int1 = 65536;
        builder.Value.Byte3 = 3;
        builder.Value.Long1 = long.MaxValue;
        builder.Value.Byte4 = 4;
        builder.Value.Double1 = Math.PI;

        using var blob = builder.CreateManagedBlobAssetReference();

        Assert.AreEqual(sizeof(MixedAlignmentStruct), blob.Length);
        Assert.AreEqual(1, blob.Value.Byte1);
        Assert.AreEqual(256, blob.Value.Short1);
        Assert.AreEqual(2, blob.Value.Byte2);
        Assert.AreEqual(65536, blob.Value.Int1);
        Assert.AreEqual(3, blob.Value.Byte3);
        Assert.AreEqual(long.MaxValue, blob.Value.Long1);
        Assert.AreEqual(4, blob.Value.Byte4);
        Assert.AreEqual(Math.PI, blob.Value.Double1);
    }

    struct BlobWithArrays
    {
        public byte Prefix;
        public BlobArray<byte> ByteArray;
        public BlobArray<int> IntArray;
        public BlobArray<long> LongArray;
        public BlobArray<MixedAlignmentStruct> StructArray;
        public int Suffix;
    }

    [Test]
    public void should_align_blob_arrays_properly()
    {
        var builder = new StructBuilder<BlobWithArrays>();
        builder.SetValue(ref builder.Value.Prefix, (byte)42);
        builder.SetArray(ref builder.Value.ByteArray, new byte[] { 1, 2, 3, 4, 5 });
        builder.SetArray(ref builder.Value.IntArray, new int[] { 100, 200, 300 });
        builder.SetArray(ref builder.Value.LongArray, new long[] { 1000, 2000 });

        var structArray = new MixedAlignmentStruct[2];
        structArray[0].Byte1 = 10;
        structArray[0].Int1 = 1000;
        structArray[0].Long1 = 10000;
        structArray[1].Byte1 = 20;
        structArray[1].Int1 = 2000;
        structArray[1].Long1 = 20000;
        builder.SetArray(ref builder.Value.StructArray, structArray);

        builder.SetValue(ref builder.Value.Suffix, 999);

        using var blob = builder.CreateManagedBlobAssetReference();

        Assert.AreEqual(42, blob.Value.Prefix);
        Assert.That(blob.Value.ByteArray.ToArray(), Is.EquivalentTo(new byte[] { 1, 2, 3, 4, 5 }));
        Assert.That(blob.Value.IntArray.ToArray(), Is.EquivalentTo(new int[] { 100, 200, 300 }));
        Assert.That(blob.Value.LongArray.ToArray(), Is.EquivalentTo(new long[] { 1000, 2000 }));
        Assert.AreEqual(2, blob.Value.StructArray.Length);
        Assert.AreEqual(10, blob.Value.StructArray[0].Byte1);
        Assert.AreEqual(1000, blob.Value.StructArray[0].Int1);
        Assert.AreEqual(10000, blob.Value.StructArray[0].Long1);
        Assert.AreEqual(20, blob.Value.StructArray[1].Byte1);
        Assert.AreEqual(2000, blob.Value.StructArray[1].Int1);
        Assert.AreEqual(20000, blob.Value.StructArray[1].Long1);
        Assert.AreEqual(999, blob.Value.Suffix);
    }

    struct BlobWithPointers
    {
        public byte Prefix;
        public BlobPtr<byte> BytePtr;
        public BlobPtr<int> IntPtr;
        public BlobPtr<long> LongPtr;
        public BlobPtr<MixedAlignmentStruct> StructPtr;
        public short Suffix;
    }

    [Test]
    public void should_align_blob_pointers_properly()
    {
        var builder = new StructBuilder<BlobWithPointers>();
        builder.SetValue(ref builder.Value.Prefix, (byte)123);
        builder.SetBuilder(ref builder.Value.BytePtr, new PtrBuilderWithNewValue<byte>(255));
        builder.SetBuilder(ref builder.Value.IntPtr, new PtrBuilderWithNewValue<int>(int.MaxValue));
        builder.SetBuilder(ref builder.Value.LongPtr, new PtrBuilderWithNewValue<long>(long.MaxValue));

        var structValue = new MixedAlignmentStruct
        {
            Byte1 = 1,
            Short1 = 2,
            Byte2 = 3,
            Int1 = 4,
            Byte3 = 5,
            Long1 = 6,
            Byte4 = 7,
            Double1 = 8.0
        };
        builder.SetBuilder(ref builder.Value.StructPtr, new PtrBuilderWithNewValue<MixedAlignmentStruct>(structValue));
        builder.SetValue(ref builder.Value.Suffix, (short)456);

        using var blob = builder.CreateManagedBlobAssetReference();

        Assert.AreEqual(123, blob.Value.Prefix);
        Assert.AreEqual(255, blob.Value.BytePtr.Value);
        Assert.AreEqual(int.MaxValue, blob.Value.IntPtr.Value);
        Assert.AreEqual(long.MaxValue, blob.Value.LongPtr.Value);
        Assert.AreEqual(1, blob.Value.StructPtr.Value.Byte1);
        Assert.AreEqual(2, blob.Value.StructPtr.Value.Short1);
        Assert.AreEqual(3, blob.Value.StructPtr.Value.Byte2);
        Assert.AreEqual(4, blob.Value.StructPtr.Value.Int1);
        Assert.AreEqual(5, blob.Value.StructPtr.Value.Byte3);
        Assert.AreEqual(6, blob.Value.StructPtr.Value.Long1);
        Assert.AreEqual(7, blob.Value.StructPtr.Value.Byte4);
        Assert.AreEqual(8.0, blob.Value.StructPtr.Value.Double1);
        Assert.AreEqual(456, blob.Value.Suffix);
    }

    struct ComplexNestedBlob
    {
        public byte Header;
        public BlobArray<BlobPtr<int>> IntPtrArray;
        public BlobPtr<BlobArray<long>> LongArrayPtr;
        public BlobString String;
        public BlobPtr<BlobString> StringPtr;
        public BlobArray<BlobArray<byte>> ByteArray2D;
        public BlobPtr<BlobPtr<BlobArray<MixedAlignmentStruct>>> NestedStructArrayPtrPtr;
        public double Footer;
    }

    [Test]
    public unsafe void should_handle_complex_nested_blob_alignment()
    {
        var builder = new StructBuilder<ComplexNestedBlob>();

        builder.SetValue(ref builder.Value.Header, (byte)200);

        var intPtrBuilders = new IBuilder<BlobPtr<int>>[]
        {
            new PtrBuilderWithNewValue<int>(100),
            new PtrBuilderWithNewValue<int>(200),
            new PtrBuilderWithNewValue<int>(300)
        };
        builder.SetArray(ref builder.Value.IntPtrArray, intPtrBuilders);

        var longArrayBuilder = new ArrayBuilder<long>(new long[] { 1000, 2000, 3000, 4000 });
        builder.SetBuilder(ref builder.Value.LongArrayPtr, new PtrBuilderWithNewValue<BlobArray<long>>(longArrayBuilder));

        builder.SetString(ref builder.Value.String, "Test alignment string");

        var stringPtrBuilder = new PtrBuilderWithNewValue<BlobString>(new BlobStringBuilder("Pointed string"));
        builder.SetBuilder(ref builder.Value.StringPtr, stringPtrBuilder);

        var byteArrays = new IBuilder<BlobArray<byte>>[]
        {
            new ArrayBuilder<byte>(new byte[] { 1, 2, 3 }),
            new ArrayBuilder<byte>(new byte[] { 4, 5, 6, 7 }),
            new ArrayBuilder<byte>(new byte[] { 8, 9 })
        };
        builder.SetArray(ref builder.Value.ByteArray2D, byteArrays);

        var structArray = new[]
        {
            new MixedAlignmentStruct { Byte1 = 10, Int1 = 100, Long1 = 1000, Double1 = 10.5 },
            new MixedAlignmentStruct { Byte1 = 20, Int1 = 200, Long1 = 2000, Double1 = 20.5 }
        };
        var structArrayBuilder = new ArrayBuilder<MixedAlignmentStruct>(structArray);
        var structArrayPtrBuilder = new PtrBuilderWithNewValue<BlobArray<MixedAlignmentStruct>>(structArrayBuilder);
        var structArrayPtrPtrBuilder = new PtrBuilderWithNewValue<BlobPtr<BlobArray<MixedAlignmentStruct>>>(structArrayPtrBuilder);
        builder.SetBuilder(ref builder.Value.NestedStructArrayPtrPtr, structArrayPtrPtrBuilder);

        builder.SetValue(ref builder.Value.Footer, Math.E);

        using var blob = builder.CreateManagedBlobAssetReference();

        Assert.AreEqual(200, blob.Value.Header);

        Assert.AreEqual(3, blob.Value.IntPtrArray.Length);
        Assert.AreEqual(100, blob.Value.IntPtrArray[0].Value);
        Assert.AreEqual(200, blob.Value.IntPtrArray[1].Value);
        Assert.AreEqual(300, blob.Value.IntPtrArray[2].Value);

        AssertAlignedWithinBlob(blob.Value.LongArrayPtr.UnsafePtr, blob);
        Assert.AreEqual(4, blob.Value.LongArrayPtr.Value.Length);
        AssertAlignedWithinBlob(blob.Value.LongArrayPtr.Value.UnsafePtr, blob, 4);
        Assert.That(blob.Value.LongArrayPtr.Value.ToArray(), Is.EqualTo(new long[] { 1000, 2000, 3000, 4000 }));

        Assert.AreEqual("Test alignment string", blob.Value.String.ToString());
        Assert.AreEqual("Pointed string", blob.Value.StringPtr.Value.ToString());

        Assert.AreEqual(3, blob.Value.ByteArray2D.Length);
        Assert.That(blob.Value.ByteArray2D[0].ToArray(), Is.EquivalentTo(new byte[] { 1, 2, 3 }));
        Assert.That(blob.Value.ByteArray2D[1].ToArray(), Is.EquivalentTo(new byte[] { 4, 5, 6, 7 }));
        Assert.That(blob.Value.ByteArray2D[2].ToArray(), Is.EquivalentTo(new byte[] { 8, 9 }));

        AssertAlignedWithinBlob(blob.Value.NestedStructArrayPtrPtr.UnsafePtr, blob);
        AssertAlignedWithinBlob(blob.Value.NestedStructArrayPtrPtr.Value.UnsafePtr, blob);
        Assert.AreEqual(structArray.Length, blob.Value.NestedStructArrayPtrPtr.Value.Value.Length);
        AssertAlignedWithinBlob(blob.Value.NestedStructArrayPtrPtr.Value.Value.UnsafePtr, blob, structArray.Length);
        Assert.That(blob.Value.NestedStructArrayPtrPtr.Value.Value.ToArray(), Is.EqualTo(structArray));

        Assert.AreEqual(Math.E, blob.Value.Footer);
    }

    struct MixedAlignmentWithPadding
    {
        public byte Byte1;
        public BlobPtr<long> LongPtr;
        public short Short1;
        public BlobArray<double> DoubleArray;
        public byte Byte2;
        public BlobPtr<BlobArray<int>> IntArrayPtr;
        public int Int1;
    }

    [Test]
    public unsafe void should_handle_mixed_alignment_with_padding()
    {
        var builder = new StructBuilder<MixedAlignmentWithPadding>();

        builder.SetValue(ref builder.Value.Byte1, (byte)111);
        builder.SetBuilder(ref builder.Value.LongPtr, new PtrBuilderWithNewValue<long>(long.MaxValue / 2));
        builder.SetValue(ref builder.Value.Short1, (short)222);
        builder.SetArray(ref builder.Value.DoubleArray, new[] { Math.PI, Math.E, Math.Sqrt(2) });
        builder.SetValue(ref builder.Value.Byte2, (byte)133);

        var intArray = new[] { 1111, 2222, 3333, 4444, 5555 };
        var intArrayBuilder = new ArrayBuilder<int>(intArray);
        builder.SetBuilder(ref builder.Value.IntArrayPtr, new PtrBuilderWithNewValue<BlobArray<int>>(intArrayBuilder));
        builder.SetValue(ref builder.Value.Int1, 999999);

        using var blob = builder.CreateManagedBlobAssetReference();

        Assert.AreEqual(111, blob.Value.Byte1);
        Assert.AreEqual(long.MaxValue / 2, blob.Value.LongPtr.Value);
        Assert.AreEqual(222, blob.Value.Short1);
        Assert.That(blob.Value.DoubleArray.ToArray(), Is.EquivalentTo(new[] { Math.PI, Math.E, Math.Sqrt(2) }));
        Assert.AreEqual(133, blob.Value.Byte2);
        AssertAlignedWithinBlob(blob.Value.IntArrayPtr.UnsafePtr, blob);
        Assert.AreEqual(intArray.Length, blob.Value.IntArrayPtr.Value.Length);
        AssertAlignedWithinBlob(blob.Value.IntArrayPtr.Value.UnsafePtr, blob, intArray.Length);
        Assert.That(blob.Value.IntArrayPtr.Value.ToArray(), Is.EqualTo(intArray));
        Assert.AreEqual(999999, blob.Value.Int1);
    }

    struct CircularReferenceBlob
    {
        public int Id;
        public BlobPtr<CircularReferenceBlob> Self;
        public BlobArray<BlobPtr<CircularReferenceBlob>> Siblings;
    }

    [Test]
    public void should_handle_circular_references_with_proper_alignment()
    {
        var builder = new StructBuilder<CircularReferenceBlob>();

        builder.SetValue(ref builder.Value.Id, 42);

        builder.SetBuilder(ref builder.Value.Self, new PtrBuilderWithRefBuilder<CircularReferenceBlob>(builder));

        var siblingBuilders = new IBuilder<BlobPtr<CircularReferenceBlob>>[]
        {
            new PtrBuilderWithRefBuilder<CircularReferenceBlob>(builder),
            new PtrBuilderWithRefBuilder<CircularReferenceBlob>(builder),
            new PtrBuilderWithRefBuilder<CircularReferenceBlob>(builder)
        };
        builder.SetArray(ref builder.Value.Siblings, siblingBuilders);

        using var blob = builder.CreateManagedBlobAssetReference();

        Assert.AreEqual(42, blob.Value.Id);
        Assert.AreEqual(42, blob.Value.Self.Value.Id);
        Assert.AreEqual(3, blob.Value.Siblings.Length);
        Assert.AreEqual(42, blob.Value.Siblings[0].Value.Id);
        Assert.AreEqual(42, blob.Value.Siblings[1].Value.Id);
        Assert.AreEqual(42, blob.Value.Siblings[2].Value.Id);

        Assert.AreEqual(42, blob.Value.Self.Value.Self.Value.Id);
        Assert.AreEqual(42, blob.Value.Siblings[0].Value.Self.Value.Id);
    }

    [Test]
    public void should_align_stream_position_correctly()
    {
        using var stream = new BlobMemoryStream();

        stream.Position = 0;
        stream.EnsureDataSize(1, 1);
        Assert.AreEqual(0, stream.Position);

        stream.Position = 1;
        stream.EnsureDataSize(4, 4);
        Assert.AreEqual(1, stream.Position);

        stream.Position = 5;
        stream.EnsureDataSize(8, 8);
        Assert.AreEqual(5, stream.Position);

        Assert.GreaterOrEqual(stream.PatchPosition, 13);
    }

    [Test]
    public void should_calculate_alignment_for_various_positions()
    {
        Assert.AreEqual(0, Utilities.Align(0, 1));
        Assert.AreEqual(0, Utilities.Align(0, 4));
        Assert.AreEqual(0, Utilities.Align(0, 8));

        Assert.AreEqual(1, Utilities.Align(1, 1));
        Assert.AreEqual(4, Utilities.Align(1, 4));
        Assert.AreEqual(8, Utilities.Align(1, 8));

        Assert.AreEqual(7, Utilities.Align(7, 1));
        Assert.AreEqual(8, Utilities.Align(7, 4));
        Assert.AreEqual(8, Utilities.Align(7, 8));

        Assert.AreEqual(15, Utilities.Align(15, 1));
        Assert.AreEqual(16, Utilities.Align(15, 4));
        Assert.AreEqual(16, Utilities.Align(15, 8));
        Assert.AreEqual(16, Utilities.Align(15, 16));

        Assert.AreEqual(100, Utilities.Align(100, 1));
        Assert.AreEqual(100, Utilities.Align(100, 4));
        Assert.AreEqual(104, Utilities.Align(100, 8));
        Assert.AreEqual(112, Utilities.Align(100, 16));
    }

    private static unsafe void AssertAlignedWithinBlob<TValue, TRoot>(
        TValue* target, ManagedBlobAssetReference<TRoot> blob, int count = 1)
        where TValue : unmanaged
        where TRoot : unmanaged
    {
        // Check bounds before dereferencing nested pointers, so malformed offsets fail safely.
        long offset = (byte*)target - (byte*)blob.UnsafePtr;
        Assert.GreaterOrEqual(offset, 0L, "The target must start inside the blob.");
        Assert.GreaterOrEqual((long)blob.Length - offset, (long)sizeof(TValue) * count,
            "The complete target must fit inside the blob.");
        Assert.AreEqual(0UL, (ulong)(nuint)target % (ulong)Utilities.AlignOf<TValue>(),
            $"The target must satisfy {typeof(TValue).Name}'s natural alignment.");
    }

    #pragma warning restore 169, 649

    struct OddPayloads
    {
        public BlobString Text;
        public BlobPtrAny Small;
        public BlobPtrAny Wide;
        public BlobPtr<long> Long;
        public BlobArray<double> Doubles;
        public BlobArrayAny Mixed;
    }

    /// <summary>Every payload starts at its own alignment, whatever odd length or smaller alignment the
    /// payload before it had (#349): end padding alone left 8-byte values 4 bytes off.</summary>
    [Test]
    public unsafe void payloads_start_at_their_own_alignment_after_odd_length_payloads()
    {
        var builder = new StructBuilder<OddPayloads>();
        builder.SetBuilder(ref builder.Value.Text, new BlobStringBuilder("abc"));
        var small = new AnyPtrBuilder();
        small.SetValue(7);
        builder.SetBuilder(ref builder.Value.Small, small);
        var wide = new AnyPtrBuilder<long>(123456789L);
        builder.SetBuilder(ref builder.Value.Wide, wide);
        builder.SetPointer(ref builder.Value.Long, 42L);
        builder.SetArray(ref builder.Value.Doubles, new[] { 1.5, 2.5 });
        var mixed = new AnyArrayBuilder();
        mixed.Add((byte)1);
        mixed.Add(5L);
        mixed.Add((short)2);
        mixed.Add(7.5);
        builder.SetBuilder(ref builder.Value.Mixed, mixed);

        using var blob = builder.CreateManagedBlobAssetReference();
        ref var value = ref blob.Value;
        long Address(void* pointer) => (long)pointer - (long)blob.UnsafePtr;

        Assert.AreEqual("abc", value.Text.ToString());
        Assert.AreEqual(7, value.Small.GetValue<int>());
        Assert.AreEqual(123456789L, value.Wide.GetValue<long>());
        Assert.AreEqual(sizeof(long), value.Wide.Size);
        Assert.AreEqual(0, Address(value.Wide.GetUnsafeValuePtr<long>()) % 8);
        Assert.AreEqual(42L, value.Long.Value);
        Assert.AreEqual(0, Address(Unsafe.AsPointer(ref value.Long.Value)) % 8);
        Assert.AreEqual(0, Address(Unsafe.AsPointer(ref value.Doubles[0])) % 8);
        Assert.AreEqual(5L, value.Mixed.GetValue<long>(1));
        Assert.AreEqual(0, Address(value.Mixed.GetUnsafeValuePtr<long>(1)) % 8);
        Assert.AreEqual((short)2, value.Mixed.GetValue<short>(2));
        Assert.AreEqual(0, Address(value.Mixed.GetUnsafeValuePtr<short>(2)) % 2);
        Assert.AreEqual(7.5, value.Mixed.GetValue<double>(3));
        Assert.AreEqual(0, Address(value.Mixed.GetUnsafeValuePtr<double>(3)) % 8);
    }

    struct SmallAnyPointers
    {
        public BlobPtrAny Byte;
        public BlobPtrAny Short;
        public BlobPtrAny UntypedByte;
        public BlobPtrAny Pointer;
    }

    /// <summary>An Any pointer's size is its value's, not the padding the stream adds after it, so a 1- or
    /// 2-byte value reads back under the default 4-byte alignment; a value with a child payload spans it.</summary>
    [Test]
    public void an_any_pointer_to_a_value_smaller_than_the_stream_alignment_reads_back()
    {
        var builder = new StructBuilder<SmallAnyPointers>();
        builder.SetBuilder(ref builder.Value.Byte, new AnyPtrBuilder<byte>(0xAB));
        builder.SetBuilder(ref builder.Value.Short, new AnyPtrBuilder<short>(-2));
        var untyped = new AnyPtrBuilder();
        untyped.SetValue((byte)7);
        builder.SetBuilder(ref builder.Value.UntypedByte, untyped);
        var pointer = new AnyPtrBuilder();
        pointer.SetValue(new PtrBuilderWithNewValue<int>(1234));
        builder.SetBuilder(ref builder.Value.Pointer, pointer);

        using var blob = builder.CreateManagedBlobAssetReference();
        ref var value = ref blob.Value;

        Assert.AreEqual(1, value.Byte.Size);
        Assert.AreEqual((byte)0xAB, value.Byte.GetValue<byte>());
        Assert.AreEqual(2, value.Short.Size);
        Assert.AreEqual((short)-2, value.Short.GetValue<short>());
        Assert.AreEqual(1, value.UntypedByte.Size);
        Assert.AreEqual((byte)7, value.UntypedByte.GetValue<byte>());
        // The 4-byte pointer and the int it points to.
        Assert.AreEqual(8, value.Pointer.Size);
    }

    struct FourByteOnly
    {
        public BlobString Text;
        public BlobArray<int> Ints;
        public BlobPtr<float> Float;
    }

    /// <summary>Payloads that need no more than the stream's alignment keep the layout they always had.</summary>
    [Test]
    public void payloads_within_the_stream_alignment_keep_their_layout()
    {
        var builder = new StructBuilder<FourByteOnly>();
        builder.SetBuilder(ref builder.Value.Text, new BlobStringBuilder("abcde"));
        builder.SetArray(ref builder.Value.Ints, new[] { 1, 2, 3 });
        builder.SetPointer(ref builder.Value.Float, 1.5f);

        var bytes = builder.CreateBlob();

        // Header (8 + 8 + 4 = 20), then "abcde" padded to 8, three ints, one float: no extra padding.
        Assert.AreEqual(20 + 8 + 12 + 4, bytes.Length);
    }

    struct AnyAfterText
    {
        public BlobString Text;
        public BlobArrayAny Mixed;
    }

    /// <summary>The offset table lands where the array records it even when the stream's own alignment is
    /// below an int's, so the patch position is unaligned as the array starts.</summary>
    [Test]
    public void an_any_array_writes_its_offset_table_where_it_records_it_under_a_loose_stream_alignment()
    {
        var builder = new StructBuilder<AnyAfterText>();
        builder.SetBuilder(ref builder.Value.Text, new BlobStringBuilder("abc"));
        var mixed = new AnyArrayBuilder();
        mixed.Add(5L);
        mixed.Add(7);
        builder.SetBuilder(ref builder.Value.Mixed, mixed);

        using var stream = new BlobMemoryStream { Alignment = 1 };
        builder.Build(stream);
        using var blob = new ManagedBlobAssetReference<AnyAfterText>(stream.ToArray());

        Assert.AreEqual("abc", blob.Value.Text.ToString());
        Assert.AreEqual(2, blob.Value.Mixed.Length);
        Assert.AreEqual(5L, blob.Value.Mixed.GetValue<long>(0));
        Assert.AreEqual(7, blob.Value.Mixed.GetValue<int>(1));
    }
}
