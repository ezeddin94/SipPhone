using NAudio.Wave;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Windows;
using SipPhone.Core;

namespace SipPhone;

/// <summary>Microphone and speaker for test calls, using SIPSorceryMedia.Windows (NAudio).</summary>
internal sealed class WindowsAudio : IAudioProvider
{
    private WindowsAudioEndPoint? _endPoint;

    /// <summary>NAudio device index, -1 = Windows default device.</summary>
    public int InputDevice { get; set; } = -1;
    public int OutputDevice { get; set; } = -1;

    public MediaEndPoints Create()
    {
        _endPoint = new WindowsAudioEndPoint(new AudioEncoder(), OutputDevice, InputDevice);
        return _endPoint.ToMediaEndPoints();
    }

    public Task SetMutedAsync(bool muted) =>
        _endPoint is null ? Task.CompletedTask : muted ? _endPoint.PauseAudio() : _endPoint.ResumeAudio();

    public static IReadOnlyList<string> InputDevices() =>
        Enumerable.Range(0, WaveInEvent.DeviceCount).Select(i => WaveInEvent.GetCapabilities(i).ProductName).ToList();

    public static IReadOnlyList<string> OutputDevices() =>
        Enumerable.Range(0, WaveOut.DeviceCount).Select(i => WaveOut.GetCapabilities(i).ProductName).ToList();
}
