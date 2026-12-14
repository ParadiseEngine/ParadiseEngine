using Paradise.Rendering.WebGPU.Internal;

namespace Paradise.Rendering.WebGPU.Test;

public class FramePacerTests
{
    [Test]
    public async Task unpaced_target_waits_for_the_previous_frame_before_each_later_submit()
    {
        var waited = new List<ulong>();
        var pacer = new FramePacer(targetPacesFrames: false, framesInFlight: 1, waited.Add);

        pacer.BeforeFrameSubmit(1);
        await Assert.That(waited).IsEmpty();

        pacer.BeforeFrameSubmit(2);
        pacer.BeforeFrameSubmit(3);
        await Assert.That(waited).IsEquivalentTo([1UL, 2UL]);
    }

    [Test]
    public async Task an_unpaced_target_with_more_frames_in_flight_waits_for_the_frame_that_many_back()
    {
        var waited = new List<ulong>();
        var pacer = new FramePacer(targetPacesFrames: false, framesInFlight: 3, waited.Add);

        for (var frame = 1UL; frame <= 5; frame++) pacer.BeforeFrameSubmit(frame);

        await Assert.That(waited).IsEquivalentTo([1UL, 2UL]);
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(9, 4)]
    public async Task frames_in_flight_are_clamped_to_one_through_four(int asked, int kept)
    {
        var pacer = new FramePacer(targetPacesFrames: false, asked, _ => { });

        await Assert.That(pacer.FramesInFlight).IsEqualTo(kept);
    }

    [Test]
    public async Task paced_target_never_waits()
    {
        var waits = 0;
        var pacer = new FramePacer(targetPacesFrames: true, framesInFlight: 1, _ => waits++);

        for (var frame = 1UL; frame <= 4; frame++) pacer.BeforeFrameSubmit(frame);

        await Assert.That(waits).IsEqualTo(0);
    }

    [Test]
    public async Task a_failed_wait_propagates_and_the_next_frame_waits_again()
    {
        var waits = 0;
        var pacer = new FramePacer(targetPacesFrames: false, framesInFlight: 1, _ =>
        {
            waits++;
            if (waits == 1) throw new TimeoutException("stalled");
        });

        pacer.BeforeFrameSubmit(1);
        await Assert.That(() => pacer.BeforeFrameSubmit(2)).Throws<TimeoutException>();
        // The stalled frame was never submitted, so the next submission is frame 2 again.
        pacer.BeforeFrameSubmit(2);

        await Assert.That(waits).IsEqualTo(2);
    }
}
