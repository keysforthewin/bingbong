using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Speech.Synthesis;

namespace bingbong
{
    /// <summary>
    /// Turns typed words into a .wav with the Windows (SAPI) text-to-speech voices.
    /// </summary>
    public static class SpeechGenerator
    {
        public static IReadOnlyList<string> GetVoices()
        {
            try
            {
                using var synth = new SpeechSynthesizer();
                return synth.GetInstalledVoices()
                    .Where(v => v.Enabled)
                    .Select(v => v.VoiceInfo.Name)
                    .ToList();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>Speaks <paramref name="text"/> into a new temp .wav and returns its path.</summary>
        public static string GenerateToTempWav(string text, string? voice)
        {
            string path = Path.Combine(Path.GetTempPath(), $"bingbong-tts-{Guid.NewGuid():N}.wav");
            using var synth = new SpeechSynthesizer();
            if (!string.IsNullOrEmpty(voice))
            {
                try { synth.SelectVoice(voice); }
                catch (ArgumentException) { /* voice gone: keep the default */ }
            }
            synth.SetOutputToWaveFile(path);
            synth.Speak(text);
            synth.SetOutputToNull(); // closes the file
            return path;
        }

        public static void TryDelete(string? path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { File.Delete(path); } catch { /* still playing or already gone */ }
        }
    }
}
