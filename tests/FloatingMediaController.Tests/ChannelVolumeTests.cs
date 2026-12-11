using FloatingMediaController.Interop;
using FloatingMediaController.Services;
using Xunit;

namespace FloatingMediaController.Tests;

public class ChannelVolumeTests
{
    /// <summary>In-memory stand-in for a session's per-channel volumes.</summary>
    private sealed class FakeChannels(params float[] levels) : IChannelAudioVolume
    {
        public float[] Levels { get; } = levels;

        public int GetChannelCount(out uint count)
        {
            count = (uint)Levels.Length;
            return 0;
        }

        public int SetChannelVolume(uint index, float level, ref Guid eventContext)
        {
            Levels[index] = level;
            return 0;
        }

        public int GetChannelVolume(uint index, out float level)
        {
            level = Levels[index];
            return 0;
        }

        public int SetAllVolumes(uint count, float[] levels, ref Guid eventContext)
        {
            Array.Copy(levels, Levels, (int)count);
            return 0;
        }

        public int GetAllVolumes(uint count, float[] levels)
        {
            Array.Copy(Levels, levels, (int)count);
            return 0;
        }
    }

    [Fact]
    public void SetLevel_KeepsChannelBalance()
    {
        var fake = new FakeChannels(1f, 0.5f);
        var volume = new AudioMixerService.ChannelSessionVolume(fake);

        Assert.True(volume.SetLevel(0.4f));

        Assert.Equal(0.4f, fake.Levels[0], 3);
        Assert.Equal(0.2f, fake.Levels[1], 3);
        Assert.Equal((0.4f, false), volume.Read());
    }

    [Fact]
    public void Mute_ZeroesChannels_AndUnmuteRestoresLevel()
    {
        var fake = new FakeChannels(0.6f, 0.6f);
        var volume = new AudioMixerService.ChannelSessionVolume(fake);

        Assert.True(volume.SetMute(true));
        Assert.All(fake.Levels, l => Assert.Equal(0f, l));
        Assert.Equal((0.6f, true), volume.Read());

        // A volume change while muted is remembered for unmute, not applied.
        Assert.True(volume.SetLevel(0.3f));
        Assert.All(fake.Levels, l => Assert.Equal(0f, l));

        Assert.True(volume.SetMute(false));
        Assert.All(fake.Levels, l => Assert.Equal(0.3f, l, 3));
        Assert.Equal((0.3f, false), volume.Read());
    }
}
