// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player.Configuration;
using LuxHPA.Player.Domain;
using LuxHPA.Player.Engine;
using LuxHPA.Player.Middleware;
using LuxHPA.Player.Outputs;
using LuxHPA.Protocol.Messages;
using BitstreamMode = LuxHPA.Player.Configuration.BitstreamMode;
using DsdWord = LuxHPA.Output.DsdWord;

namespace LuxHPA.Player.Tests;

/// <summary>
/// The formats advertised in <c>Hello</c>: each one must bind on the output read
/// </summary>
public class CapabilitiesTests
{
    #region Public methods

    /// <summary>
    /// Mixed PCM and DSD rates keep every PCM rate and advertise DSD only at the rate the device takes
    /// </summary>
    [Fact]
    public void MixedRatesPreservePcmAndRestrictDsdToTheReadRate()
    {
        Selection selection = MixedSelection();
        Capabilities capabilities = Capabilities(Config(OutputTarget.CoreAudio, true), selection);

        Assert.Equal([48_000u, 44_100u], PcmRates(capabilities));
        Assert.Equal([2_822_400u, 2_822_400u], DsdRates(capabilities));
        Assert.Equal([2_822_400u], selection.BitstreamRates(BitstreamMode.Dop));
        Assert.Empty(selection.BitstreamRates(BitstreamMode.Native8));
        AssertEveryAdvertisedFormatBinds(selection, capabilities);

        AudioFormat.Dsd unsupported = new AudioFormat.Dsd
        {
            Packing = DsdPacking.Raw,
            Layout = DsdLayout.Interleaved,
            BitRateHz = 3_072_000,
            Channels = 2,
            BitOrder = DsdBitOrder.MsbFirst,
        };
        Assert.Null(RawStream.CanonicalFormat(unsupported, out CanonicalAudioFormat canonical));
        Assert.Null(selection.BindingFor(canonical, new EndpointEpoch(0)));
    }

    /// <summary>
    /// Without <c>-D</c> no DSD format is advertised
    /// </summary>
    [Fact]
    public void DopDisabledNeverAnnouncesDsd()
    {
        Selection selection = MixedSelection();
        Capabilities capabilities = Capabilities(Config(OutputTarget.CoreAudio, false), selection);

        Assert.Equal([48_000u, 44_100u], PcmRates(capabilities));
        Assert.Empty(DsdRates(capabilities));
        AssertEveryAdvertisedFormatBinds(selection, capabilities);
    }

    /// <summary>
    /// Software volume advertises no DSD, since the player cannot attenuate it
    /// </summary>
    [Fact]
    public void SoftwareVolumeNeverAnnouncesDsd()
    {
        Selection selection = MixedSelection();
        AppConfig config = Config(OutputTarget.CoreAudio, true);
        config.Volume = VolumeMode.Software;
        Capabilities capabilities = Capabilities(config, selection);

        Assert.Equal([48_000u, 44_100u], PcmRates(capabilities));
        Assert.Empty(DsdRates(capabilities));
        Assert.Null(Info.PlayerInfo(config, null, null).Options!.Dsd);
    }

    /// <summary>
    /// Hardware and fixed volume advertise DSD
    /// </summary>
    /// <param name="volume">The volume mode</param>
    [Theory]
    [InlineData(VolumeMode.Hardware)]
    [InlineData(VolumeMode.Fixed)]
    public void HardwareAndFixedVolumeAnnounceDsd(VolumeMode volume)
    {
        Selection selection = MixedSelection();
        AppConfig config = Config(OutputTarget.CoreAudio, true);
        config.Volume = volume;

        Assert.Equal([2_822_400u, 2_822_400u], DsdRates(Capabilities(config, selection)));
        Assert.NotNull(Info.PlayerInfo(config, null, null).Options!.Dsd);
    }

    /// <summary>
    /// A device that takes no DSD advertises none
    /// </summary>
    [Fact]
    public void NoDsdReadNeverAnnouncesDsd()
    {
        Selection selection = ReadSelection([44_100, 48_000], []);
        Capabilities capabilities = Capabilities(Config(OutputTarget.CoreAudio, true), selection);

        Assert.Equal([48_000u, 44_100u], PcmRates(capabilities));
        Assert.Empty(DsdRates(capabilities));
        AssertEveryAdvertisedFormatBinds(selection, capabilities);
    }

    /// <summary>
    /// A device that takes only DSD advertises DSD and no PCM
    /// </summary>
    [Fact]
    public void DsdOnlyReadIsAnnouncedWithoutInventingPcm()
    {
        Selection selection = ReadSelection([], [352_800]);
        Capabilities capabilities = Capabilities(Config(OutputTarget.CoreAudio, true), selection);

        Assert.Empty(PcmRates(capabilities));
        Assert.Equal([5_644_800u, 5_644_800u], DsdRates(capabilities));
        AssertEveryAdvertisedFormatBinds(selection, capabilities);
    }

    /// <summary>
    /// Both DSD bit orders are advertised, at the rate the bitstream mode carries
    /// </summary>
    /// <param name="mode">The DSD mode of the stdout output</param>
    /// <param name="expectedRate">The DSD bit rate the mode carries at 352.8 kHz</param>
    [Theory]
    [InlineData(BitstreamMode.Native8, 2_822_400u)]
    [InlineData(BitstreamMode.Native16, 5_644_800u)]
    [InlineData(BitstreamMode.Native32, 11_289_600u)]
    [InlineData(BitstreamMode.Dop, 5_644_800u)]
    public void BothDsdBitOrdersAreAnnouncedAndModeQuantumIsRespected(BitstreamMode mode, uint expectedRate)
    {
        AppConfig config = Config(OutputTarget.Stdout, true);
        config.Stdout.Format = PcmFormat.S32Le;
        config.Stdout.DsdMode = mode;
        config.Rates = [352_800u];
        Assert.Null(Selection.Create(config, null, null, out Selection selection));
        Capabilities capabilities = Capabilities(config, selection);

        Assert.Equal([352_800u], PcmRates(capabilities));
        Assert.Equal([expectedRate, expectedRate], DsdRates(capabilities));
        Assert.Equal([DsdBitOrder.MsbFirst, DsdBitOrder.LsbFirst],
            capabilities.Formats.AsSpan().ToArray().OfType<AudioFormat.Dsd>().Select(format => format.BitOrder));
        Assert.Equal([expectedRate], selection.BitstreamRates(mode));
        AssertEveryAdvertisedFormatBinds(selection, capabilities);
    }

    /// <summary>
    /// ALSA with <c>-D :native</c> takes the native word the device declares, the one that reaches the highest DSD
    /// rate; a device that declares none announces no DSD
    /// </summary>
    [Fact]
    public void AlsaNativeTakesTheWordTheDeviceDeclares()
    {
        AppConfig config = Config(OutputTarget.Alsa, true);
        Support pcm = new Support(SupportKind.Pcm, (uint)PcmFormat.S32Le, Access.Any, [44_100u], 0, 0);
        DeviceQuery words = new DeviceQuery(null, null,
        [
            pcm,
            new Support(SupportKind.NativeDsd, (uint)DsdWord.U8, Access.Any, [2_822_400u, 5_644_800u, 11_289_600u], 0, 0),
            new Support(SupportKind.NativeDsd, (uint)DsdWord.U32Be, Access.Any, [2_822_400u, 5_644_800u, 11_289_600u, 22_579_200u], 0, 0),
        ], false, null, null);
        DeviceQuery pcmOnly = new DeviceQuery(null, null, [pcm], false, null, null);

        Assert.Equal(DsdFormat.U32Be, Endpoints.DeclaredStorage(words, null));
        Assert.Null(Endpoints.DeclaredStorage(pcmOnly, null));

        config.Alsa.Bitstream = DsdFormat.U32Be;
        Selection selection = Selection.Read(config, words);
        Capabilities capabilities = Capabilities(config, selection);

        Assert.Equal(BitstreamMode.Native32, selection.DsdMode);
        Assert.Equal(22_579_200u, DsdRates(capabilities).Max());
        AssertEveryAdvertisedFormatBinds(selection, capabilities);

        config.Alsa.Bitstream = null;
        Selection none = Selection.Read(config, pcmOnly);
        Assert.Null(none.DsdMode);
        Assert.Empty(DsdRates(Capabilities(config, none)));
    }

    /// <summary>
    /// A player that decodes Opus declares it when its device plays PCM at 48 kHz, which Opus decodes to; a player that
    /// does not decode it, or a device without 48 kHz, declares none
    /// </summary>
    [Fact]
    public void OpusIsDeclaredOnlyByADecoderWithPcmAt48Kilohertz()
    {
        Selection selection = MixedSelection();
        AppConfig config = Config(OutputTarget.CoreAudio, false);

        Assert.Empty(OpusFormats(Capabilities(config, selection)));
        config.OpusDecoders = () => throw new NotSupportedException("the capabilities create no decoder");
        Capabilities capabilities = Capabilities(config, selection);
        Assert.Equal([new AudioFormat.Opus { SampleRateHz = 48_000, Channels = 2 }], OpusFormats(capabilities));
        Assert.Equal([48_000u, 44_100u], PcmRates(capabilities));
        AssertEveryAdvertisedFormatBinds(selection, capabilities);
        Assert.Empty(OpusFormats(Capabilities(config, ReadSelection([44_100, 96_000], []))));
    }

    #endregion

    #region Private methods

    /// <summary>
    /// The Opus formats advertised
    /// </summary>
    /// <param name="capabilities">The capabilities</param>
    /// <returns>The Opus formats</returns>
    private static AudioFormat.Opus[] OpusFormats(Capabilities capabilities) =>
        capabilities.Formats.AsSpan().ToArray().OfType<AudioFormat.Opus>().ToArray();

    /// <summary>
    /// A CoreAudio selection from a device that takes S32 PCM at <paramref name="pcm"/> and DoP over S32 at the
    /// <paramref name="dop"/> carrier rates
    /// </summary>
    /// <param name="pcm">The PCM rates of the device</param>
    /// <param name="dop">The DoP carrier rates of the device</param>
    /// <returns>The selection read from the device</returns>
    private static Selection ReadSelection(uint[] pcm, uint[] dop)
    {
        DeviceQuery query = new DeviceQuery(null, null,
        [
            new Support(SupportKind.Pcm, (uint)PcmFormat.S32Le, Access.Any, pcm, 0, 0),
            new Support(SupportKind.Dop, (uint)PcmFormat.S32Le, Access.Any, dop.Select(rate => rate * 16).ToArray(), 0, 0),
        ], false, null, null);
        return Selection.Read(new AppConfig { Output = OutputTarget.CoreAudio, Access = Access.Exclusive }, query);
    }

    /// <summary>
    /// A selection with PCM at 44.1 and 48 kHz and DoP at 176.4 kHz
    /// </summary>
    /// <returns>The selection read from the device</returns>
    private static Selection MixedSelection() => ReadSelection([44_100, 48_000], [176_400]);

    /// <summary>
    /// A player on <paramref name="output"/> with hardware volume, which may declare DSD
    /// </summary>
    /// <param name="output">The backend</param>
    /// <param name="dop">Whether the output carries DSD</param>
    /// <returns>The configuration</returns>
    private static AppConfig Config(OutputTarget output, bool dop) =>
        new AppConfig { Output = output, Dop = dop, Volume = VolumeMode.Hardware };

    /// <summary>
    /// The capabilities the player advertises for <paramref name="config"/> on <paramref name="selection"/>
    /// </summary>
    /// <param name="config">The configuration of the player</param>
    /// <param name="selection">The selection read from the device</param>
    /// <returns>The capabilities, which must build without error</returns>
    private static Capabilities Capabilities(AppConfig config, Selection selection)
    {
        Assert.Null(Client.Capabilities(config, selection, out Capabilities capabilities));
        return capabilities;
    }

    /// <summary>
    /// The DSD bit rates advertised, in order
    /// </summary>
    /// <param name="capabilities">The capabilities</param>
    /// <returns>The bit rate of each DSD format</returns>
    private static uint[] DsdRates(Capabilities capabilities) =>
        capabilities.Formats.AsSpan().ToArray().OfType<AudioFormat.Dsd>().Select(format => format.BitRateHz).ToArray();

    /// <summary>
    /// The PCM sample rates advertised, in order
    /// </summary>
    /// <param name="capabilities">The capabilities</param>
    /// <returns>The sample rate of each PCM format</returns>
    private static uint[] PcmRates(Capabilities capabilities) =>
        capabilities.Formats.AsSpan().ToArray().OfType<AudioFormat.Pcm>().Select(format => format.SampleRateHz).ToArray();

    /// <summary>
    /// Every format in <paramref name="capabilities"/> has a binding in <paramref name="selection"/>
    /// </summary>
    /// <param name="selection">The selection read from the device</param>
    /// <param name="capabilities">The capabilities advertised</param>
    private static void AssertEveryAdvertisedFormatBinds(Selection selection, Capabilities capabilities)
    {
        foreach (AudioFormat format in capabilities.Formats)
        {
            Assert.Null(AudioStreams.CanonicalFormat(format, out CanonicalAudioFormat canonical));
            Assert.True(selection.BindingFor(canonical, new EndpointEpoch(0)) is not null,
                $"advertised format has no binding: {format}");
        }
    }

    #endregion
}
