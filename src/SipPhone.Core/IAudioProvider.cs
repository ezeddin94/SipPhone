using SIPSorceryMedia.Abstractions;

namespace SipPhone.Core;

/// <summary>
/// Supplies the audio source and sink for a test call. The Windows app uses microphone and
/// speaker; tests use a generated tone.
/// </summary>
public interface IAudioProvider
{
    /// <summary>Creates fresh end points for one call.</summary>
    MediaEndPoints Create();

    /// <summary>Stops or resumes sending microphone audio.</summary>
    Task SetMutedAsync(bool muted);
}
