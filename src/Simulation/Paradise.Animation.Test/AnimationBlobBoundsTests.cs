using System.Runtime.CompilerServices;

using Paradise.Animation.Offline;

namespace Paradise.Animation.Test;

/// <summary>Cooked clip blobs and ozz archives are untrusted bytes: a corrupt length, offset or count is
/// refused as <see cref="InvalidDataException"/> before anything follows it or allocates for it.</summary>
public class AnimationBlobBoundsTests
{
    // The in-memory layout the blob stores, which Marshal.OffsetOf does not report for a bool field.
    private static ClipBlob s_clip;
    private static ClipChannelBlob s_channel;
    private static readonly int s_channelsField = Offset(ref s_clip, ref s_clip.Channels);
    private static readonly int s_timesField = Offset(ref s_channel, ref s_channel.Times);
    private static readonly int s_pathField = Offset(ref s_channel, ref s_channel.Path);
    private static readonly int s_channelSize = Unsafe.SizeOf<ClipChannelBlob>();

    private static int Offset<TStruct, TField>(ref TStruct owner, ref TField field) =>
        (int)Unsafe.ByteOffset(ref Unsafe.As<TStruct, byte>(ref owner), ref Unsafe.As<TField, byte>(ref field));

    private static byte[] Clip() => ClipFormat.Write(new ClipData("Walk",
    [
        new ClipChannelData(1, ChannelPath.Rotation, false, [0f, 0.5f], [0, 0, 0, 1, 0, 0, 0.7071068f, 0.7071068f]),
        new ClipChannelData(0, ChannelPath.Translation, true, [0f, 1f], [0, 1, 0, 0, 2, 0]),
    ]));

    /// <summary>Where channel <paramref name="index"/>'s header sits: a blob array's offset is relative to its own field.</summary>
    private static int Channel(byte[] bytes, int index) =>
        s_channelsField + BitConverter.ToInt32(bytes, s_channelsField) + index * s_channelSize;

    /// <summary>The message <see cref="ClipFormat.Open"/> refused the bytes with, or "opened".</summary>
    private static string Refused(byte[] bytes)
    {
        try
        {
            ClipFormat.Open(bytes).Dispose();
            return "opened";
        }
        catch (InvalidDataException error)
        {
            return error.Message;
        }
    }

    [Test]
    public async Task a_clip_blob_shorter_than_its_root_is_refused_before_it_is_read()
    {
        var bytes = Clip()[..12];

        await Assert.That(Refused(bytes)).Contains("at least");
    }

    [Test]
    public async Task a_clip_blob_of_another_version_is_refused_before_any_member_is_touched()
    {
        var bytes = Clip();
        BitConverter.TryWriteBytes(bytes.AsSpan(4), ClipBlob.ExpectedVersion + 1);

        await Assert.That(Refused(bytes)).Contains("version");
    }

    [Test]
    [Arguments(1_000_000, 2)]
    [Arguments(-1_000_000, 2)]
    [Arguments(0, int.MaxValue)]
    [Arguments(0, -1)]
    public async Task a_channel_array_reaching_outside_the_blob_is_refused(int offsetShift, int length)
    {
        var bytes = Clip();
        var offset = BitConverter.ToInt32(bytes, s_channelsField);
        BitConverter.TryWriteBytes(bytes.AsSpan(s_channelsField), offset + offsetShift);
        BitConverter.TryWriteBytes(bytes.AsSpan(s_channelsField + 4), length);

        await Assert.That(Refused(bytes)).Contains("channel array");
    }

    [Test]
    public async Task a_misaligned_channel_array_is_refused()
    {
        var bytes = Clip();
        BitConverter.TryWriteBytes(bytes.AsSpan(s_channelsField + 4), 1);
        var offset = BitConverter.ToInt32(bytes, s_channelsField);
        BitConverter.TryWriteBytes(bytes.AsSpan(s_channelsField), offset - 1);

        await Assert.That(Refused(bytes)).Contains("aligned");
    }

    [Test]
    [Arguments(10_000_000, 2)]
    [Arguments(0, 1 << 28)]
    public async Task a_channel_whose_key_times_leave_the_blob_is_refused(int offsetShift, int length)
    {
        var bytes = Clip();
        var times = Channel(bytes, 1) + s_timesField;
        BitConverter.TryWriteBytes(bytes.AsSpan(times), BitConverter.ToInt32(bytes, times) + offsetShift);
        BitConverter.TryWriteBytes(bytes.AsSpan(times + 4), length);

        await Assert.That(Refused(bytes)).Contains("channel 1's key times");
    }

    [Test]
    public async Task a_channel_with_an_unknown_path_or_a_negative_joint_is_refused()
    {
        var unknownPath = Clip();
        unknownPath[Channel(unknownPath, 0) + s_pathField] = 7;
        var negativeJoint = Clip();
        BitConverter.TryWriteBytes(negativeJoint.AsSpan(Channel(negativeJoint, 1)), -3);

        await Assert.That(Refused(unknownPath)).Contains("unknown path 7");
        await Assert.That(Refused(negativeJoint)).Contains("joint -3");
    }

    [Test]
    public async Task an_intact_clip_blob_still_opens()
    {
        using var opened = ClipFormat.Open(Clip());

        await Assert.That(opened.Value.Channels.Length).IsEqualTo(2);
        await Assert.That(opened.Value.Name.ToString()).IsEqualTo("Walk");
    }

    /// <summary>Counts by their place after duration and track count: 0 the name length, 1 the
    /// timepoints, 2 the translation keys (tripled for their values), 5 the translation i-frame bytes.</summary>
    [Test]
    [Arguments(0, int.MaxValue)]
    [Arguments(1, int.MaxValue)]
    [Arguments(2, int.MaxValue)]
    [Arguments(2, 0x55555556)]
    [Arguments(5, int.MaxValue)]
    public async Task an_archive_count_larger_than_the_archive_is_refused_without_allocating_for_it(int field, int count)
    {
        using var skeleton = TestRigs.Chain();
        var raw = new RawAnimation { Name = "Walk", Duration = 1f };
        for (var i = 0; i < skeleton.Value.JointCount; i++) raw.Tracks.Add(new RawTrack());
        using var built = AnimationBuilder.Build(raw);
        var bytes = OzzArchive.WriteAnimation(ref built.Value);
        var counts = 1 + OzzArchive.AnimationTag.Length + 1 + 4 + 4 + 4;
        BitConverter.TryWriteBytes(bytes.AsSpan(counts + field * 4), count);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = await Assert.That(() => OzzArchive.ReadAnimation(bytes)).Throws<InvalidDataException>();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(error!.Message).Contains("ends inside");
        await Assert.That(allocated).IsLessThan(1L << 20);
    }

    [Test]
    public async Task a_skeleton_name_block_larger_than_the_archive_is_refused()
    {
        using var chain = TestRigs.Chain();
        var bytes = OzzArchive.WriteSkeleton(ref chain.Value);
        var charCount = 1 + OzzArchive.SkeletonTag.Length + 1 + 4 + 4;
        BitConverter.TryWriteBytes(bytes.AsSpan(charCount), int.MaxValue);

        var error = await Assert.That(() => OzzArchive.ReadSkeleton(bytes)).Throws<InvalidDataException>();

        await Assert.That(error!.Message).Contains("ends inside");
    }
}
