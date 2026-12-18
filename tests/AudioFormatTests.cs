// Unit tests for per-profile audio format settings. Compile and run with tests\run-tests.ps1.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DisplaySwap
{
    class SimBackend : IAudioBackend
    {
        public AudioFormatState State;
        public AudioCaps Options = MakeCaps();
        public readonly List<string> Calls = new List<string>();
        public bool FormatResetsFullRangeToLayout = true;
        public bool SpatialOffResetsFormat;
        public bool FailSpatial;
        public string FailSpatialFor;
        public string SpatialFailureStatus = "LicenseNotValidForAudioEndpoint";
        public bool FailMasks;
        public int FailMasksAfter = -1;
        int masksAttempts;
        public bool FailFormat;
        public bool FailBlob;
        DateTime now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static AudioCaps MakeCaps(params uint[] layouts)
        {
            var c = new AudioCaps { SpatialSupported = true };
            if (layouts == null || layouts.Length == 0) layouts = new uint[] { 0x63F, 0xFF, 0x60F, 0x3F, 0x33, 0x107, 0x3 };
            c.SupportedLayouts.AddRange(layouts);
            c.AvailableSpatial.Add(new SpatialMode { Guid = AudioFormat.OffGuid, Name = "Off" });
            c.AvailableSpatial.Add(new SpatialMode { Guid = "{B53D940C-B846-4831-9F76-D102B9B725A0}", Name = "Windows Sonic for Headphones" });
            c.AvailableSpatial.Add(new SpatialMode { Guid = "{A289735D-FA3E-4E35-9D7D-B6F896ACB2E7}", Name = "Dolby Atmos for Home Theater" });
            return c;
        }

        public AudioFormatState Read(string deviceId) { return State.Clone(); }
        public AudioCaps CapsFor(string deviceId) { return Options; }
        public AudioCaps Caps(string deviceId) { return Options; }
        public void Wait(int ms) { now = now.AddMilliseconds(ms); }
        public DateTime Now { get { return now; } }

        public SpatialWriteResult WriteSpatial(string deviceId, string subtype)
        {
            Calls.Add("spatial:" + subtype);
            if (FailSpatial || (FailSpatialFor != null && subtype == FailSpatialFor)) return new SpatialWriteResult { Succeeded = false, Status = SpatialFailureStatus };
            bool wasOn = (AudioFormat.NormalizeGuid(State.ActiveSpatial) ?? AudioFormat.OffGuid) != AudioFormat.OffGuid;
            State.ActiveSpatial = subtype;
            if (subtype == AudioFormat.OffGuid && wasOn && SpatialOffResetsFormat)
            {
                // What an HDMI TV did on hardware: turning Atmos off drops the output to 2ch 48 kHz.
                State.FormatMask = 0x3; State.Channels = 2; State.Rate = 48000; State.Bits = 16; State.ValidBits = 16;
                State.FormatBlob = AudioFormat.BuildWfx(0x3u, 48000, 16, 16);
            }
            if (subtype != AudioFormat.OffGuid)
            {
                uint imposed = AudioFormat.ImposedMask(subtype);
                if (imposed != 0)
                {
                    State.FormatMask = imposed;
                    State.Channels = (int)AudioFormat.PopCount(imposed);
                    State.FormatBlob = AudioFormat.BuildWfx(imposed, State.Rate > 0 ? State.Rate : 48000, State.Bits > 0 ? State.Bits : 16, State.ValidBits > 0 ? State.ValidBits : 16);
                }
            }
            return new SpatialWriteResult { Succeeded = true, Status = "Succeeded" };
        }

        public int WriteFormat(string deviceId, uint mask, AudioFormatState current)
        {
            Calls.Add("format:0x" + mask.ToString("X"));
            if (FailFormat) return unchecked((int)0x80004005);
            State.ActiveSpatial = AudioFormat.OffGuid;   // 1f.1: any format write turns spatial audio off
            State.FormatMask = mask;
            State.Channels = (int)AudioFormat.PopCount(mask);
            int rate = current != null && current.Rate > 0 ? current.Rate : 48000;
            int bits = current != null && current.Bits > 0 ? current.Bits : 16;
            int valid = current != null && current.ValidBits > 0 ? current.ValidBits : bits;
            State.Rate = rate; State.Bits = bits; State.ValidBits = valid;
            State.FormatBlob = AudioFormat.BuildWfx(mask, rate, bits, valid);
            if (FormatResetsFullRangeToLayout) State.FullRange = mask;
            return 0;
        }

        public int WriteFormatBlob(string deviceId, byte[] blob)
        {
            uint mask = blob != null && blob.Length >= 24 ? BitConverter.ToUInt32(blob, 20) : 0;
            Calls.Add("blob:0x" + mask.ToString("X"));
            if (FailBlob) return unchecked((int)0x80004005);
            State.FormatBlob = (byte[])blob.Clone();
            State.FormatMask = mask;
            State.Channels = blob != null && blob.Length >= 4 ? (int)BitConverter.ToUInt16(blob, 2) : 0;
            State.Rate = blob != null && blob.Length >= 8 ? BitConverter.ToInt32(blob, 4) : 0;
            State.Bits = blob != null && blob.Length >= 16 ? (int)BitConverter.ToUInt16(blob, 14) : 0;
            State.ValidBits = blob != null && blob.Length >= 20 ? (int)BitConverter.ToUInt16(blob, 18) : State.Bits;
            State.ActiveSpatial = AudioFormat.OffGuid;   // 1f.1
            return 0;
        }

        public int WriteMasks(string deviceId, uint? physicalSpeakers, uint? fullRangeSpeakers)
        {
            Calls.Add("masks:" + (physicalSpeakers.HasValue ? "p=0x" + physicalSpeakers.Value.ToString("X") : "p=-") +
                      "," + (fullRangeSpeakers.HasValue ? "f=0x" + fullRangeSpeakers.Value.ToString("X") : "f=-"));
            masksAttempts++;
            if (FailMasks || (FailMasksAfter >= 0 && masksAttempts > FailMasksAfter)) return unchecked((int)0x80004005);
            if (physicalSpeakers.HasValue) State.PhysicalSpeakers = physicalSpeakers.Value;
            if (fullRangeSpeakers.HasValue) State.FullRange = fullRangeSpeakers.Value;
            return 0;
        }
    }

    static class Tests
    {
        static int passed;
        static readonly List<string> failed = new List<string>();
        const string Sonic = "{B53D940C-B846-4831-9F76-D102B9B725A0}";
        const string AtmosHT = "{A289735D-FA3E-4E35-9D7D-B6F896ACB2E7}";
        const string DtsXUltra = "{ADAFD3C6-AC4C-404A-836A-9615E9060564}";
        const string Off = AudioFormat.OffGuid;

        static void Check(bool cond, string name)
        {
            if (cond) { passed++; Console.WriteLine("PASS  " + name); }
            else { failed.Add(name); Console.WriteLine("FAIL  " + name); }
        }
        static void Eq<T>(T actual, T expected, string name)
        {
            bool ok = EqualityComparer<T>.Default.Equals(actual, expected);
            Check(ok, name + (ok ? "" : " (expected " + expected + ", got " + actual + ")"));
        }

        static AudioFormatState St(uint mask, uint? phys, uint? full, string spatial, int rate = 48000, int bits = 16)
        {
            return new AudioFormatState {
                DeviceId = "test", Ok = true, FormatMask = mask,
                Channels = (int)AudioFormat.PopCount(mask), Rate = rate, Bits = bits, ValidBits = bits,
                FormatBlob = AudioFormat.BuildWfx(mask, rate, bits, bits),
                PhysicalSpeakers = phys, FullRange = full, SpatialSupported = true,
                ActiveSpatial = AudioFormat.NormalizeGuid(spatial) ?? Off
            };
        }

        static Profile Prof(bool ch, uint mask, bool fr, uint fullMask, bool sp, string spatial, string audioName = "LG TV")
        {
            return new Profile {
                Name = "Test", AudioId = "{0.0.0.00000000}.{test}", AudioName = audioName,
                SetChannels = ch, ChannelMask = mask, SetFullRange = fr, FullRangeMask = fullMask,
                SetSpatial = sp, SpatialFormat = spatial
            };
        }

        static AudioApplyResult Run(Profile p, SimBackend be, Action<string> log = null)
        {
            return AudioFormat.Apply(p, be, "test", log);
        }

        static void Main()
        {
            OldProfiles();
            RoundTrip();
            Normalization();
            SpeakerNamesTests();
            WakeSound();
            KnownAudioRoundTrip();
            FullRangeOptions();
            FullRangeGroupBits();
            IgnoredWhenChannelsOff();
            SnapshotCapture();
            ZeroWrites();
            Rules();
            Conflicts();
            UnavailableAndMissing();
            Rollback();
            FullyMatchesTests();
            Console.WriteLine();
            Console.WriteLine(passed + " passed, " + failed.Count + " failed");
            if (failed.Count > 0)
            {
                Console.WriteLine("FAILED:");
                foreach (var f in failed) Console.WriteLine("  " + f);
                Environment.Exit(1);
            }
        }

        static void OldProfiles()
        {
            try { File.Delete(Store.FilePath); } catch { }
            var old = "{\"Profiles\":[{\"Name\":\"Old\",\"Hotkey\":\"\",\"AudioId\":\"{0.0.0.00000000}.{old}\",\"AudioName\":\"Speakers\",\"Layout\":null,\"Displays\":[]}]," +
                      "\"Settings\":{\"CloseToTray\":true,\"ConfirmAfterSwitch\":false,\"ConfirmSeconds\":15}}";
            File.WriteAllText(Store.FilePath, old, Encoding.UTF8);
            var store = Store.Load();
            Eq(store.Profiles.Count, 1, "old profiles.json: one profile loaded");
            if (store.Profiles.Count == 1)
            {
                var p = store.Profiles[0];
                Check(p.SetChannels == false, "old profile: SetChannels false");
                Eq(p.ChannelMask, 0u, "old profile: ChannelMask 0");
                Check(p.SetFullRange == false, "old profile: SetFullRange false");
                Eq(p.FullRangeMask, 0u, "old profile: FullRangeMask 0");
                Check(p.SetSpatial == false, "old profile: SetSpatial false");
                Check(p.SpatialFormat == null, "old profile: SpatialFormat null");
            }
        }

        static void RoundTrip()
        {
            var store = new Store();
            var p = Prof(true, 0x60F, true, 0x3, true, AtmosHT);
            p.Name = "Round";
            store.Profiles.Add(p);
            var p2 = Prof(true, 0x3F, true, 0x30, true, Off);
            p2.Name = "Back51";
            store.Profiles.Add(p2);
            try { File.Delete(Store.FilePath); } catch { }
            store.Save();
            var loaded = Store.Load();
            Eq(loaded.Profiles.Count, 2, "round-trip: two profiles");
            var a = loaded.Find("Round");
            Check(a != null, "round-trip: profile found");
            if (a != null)
            {
                Check(a.SetChannels, "round-trip: SetChannels");
                Eq(a.ChannelMask, 0x60Fu, "round-trip: ChannelMask 0x60F");
                Check(a.SetFullRange, "round-trip: SetFullRange");
                Eq(a.FullRangeMask, 0x3u, "round-trip: FullRangeMask");
                Check(a.SetSpatial, "round-trip: SetSpatial");
                Eq(a.SpatialFormat, AtmosHT, "round-trip: SpatialFormat");
            }
            var b = loaded.Find("Back51");
            Check(b != null, "round-trip: second 5.1 profile found");
            if (b != null)
            {
                Eq(b.ChannelMask, 0x3Fu, "round-trip: 5.1 back stays 0x3F (distinct from 0x60F)");
                Eq(b.FullRangeMask, 0x30u, "round-trip: FullRangeMask 0x30");
                Eq(b.SpatialFormat, Off, "round-trip: Off GUID");
            }
        }

        static void Normalization()
        {
            Eq(AudioFormat.NormalizeFullRange(0x3, 0x63F), 0x3u, "normalize full-range front-only");
            Eq(AudioFormat.NormalizeFullRange(0x3 | 0x630, 0x63F), 0x633u, "normalize full-range front+surround");
            Eq(AudioFormat.NormalizeFullRange(0x630, 0x63F), 0u, "normalize full-range surround without front is dropped");
            Eq(AudioFormat.NormalizeFullRange(0x3 | 0x30, 0x3F), 0x33u, "normalize full-range 5.1 back");
            Eq(AudioFormat.NormalizeFullRange(0x3 | 0x600, 0x60F), 0x603u, "normalize full-range 5.1 side");
            Eq(AudioFormat.ImposedMask(Sonic), 0x3u, "Sonic imposes 0x3");
            Eq(AudioFormat.ImposedMask(AtmosHT), 0x63Fu, "Atmos HT imposes 0x63F");
            Eq(AudioFormat.ImposedMask(DtsXUltra), 0u, "DTS:X Ultra imposed format unknown");
            Check(AudioFormat.LayoutName(0x60F) != AudioFormat.LayoutName(0x3F), "two 5.1 layouts have different labels");
        }

        static string Names(uint mask)
        {
            return string.Join(", ", AudioFormat.SpeakerNames(mask));
        }

        static void KnownAudioRoundTrip()
        {
            // Remembered output options are saved in profiles.json; a file that fails to load would lose every profile.
            var st = new Store();
            st.Profiles.Add(new Profile { Name = "TV", AudioName = "LG TV", SetChannels = true, ChannelMask = 0x63F });
            st.Settings.KnownAudio = new List<KnownAudioOutput> { new KnownAudioOutput {
                Id = "{0.0.0.00000000}.{tv}", Name = "LG TV",
                Layouts = new List<uint> { 0x63F, 0x60F, 0x3 },
                Spatial = new List<SpatialMode> { new SpatialMode { Guid = Off, Name = "Off" }, new SpatialMode { Guid = AtmosHT, Name = "Dolby Atmos for Home Theater" } } } };
            var back = Store.FromJson<Store>(Store.ToJson(st));
            Check(back != null && back.Profiles.Count == 1 && back.Profiles[0].ChannelMask == 0x63F, "known audio: profiles survive the round trip");
            var k = back == null || back.Settings == null || back.Settings.KnownAudio == null ? null : back.Settings.KnownAudio.FirstOrDefault();
            Check(k != null && k.Id == "{0.0.0.00000000}.{tv}" && k.Name == "LG TV", "known audio: output id and name saved");
            Check(k != null && k.Layouts != null && k.Layouts.SequenceEqual(new uint[] { 0x63F, 0x60F, 0x3 }), "known audio: layouts saved");
            Check(k != null && k.Spatial != null && k.Spatial.Count == 2 && k.Spatial[1].Name == "Dolby Atmos for Home Theater", "known audio: spatial modes saved");
            var old = Store.FromJson<Store>("{\"Profiles\":[],\"Settings\":{\"CloseToTray\":true}}");
            Check(old != null && old.Settings != null && old.Settings.KnownAudio == null, "known audio: older files without it still load");
        }

        static void WakeSound()
        {
            var wav = AudioWake.NearSilentWav(2000);
            Eq(wav.Length, 44 + 48000 * 2 * 2 * 2, "wake sound: 2 s of 48 kHz 16-bit stereo");
            Check(System.Text.Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && System.Text.Encoding.ASCII.GetString(wav, 8, 4) == "WAVE", "wake sound: RIFF/WAVE header");
            Eq((int)BitConverter.ToInt16(wav, 20), 1, "wake sound: PCM");
            Eq((int)BitConverter.ToInt16(wav, 22), 2, "wake sound: 2 channels");
            Eq(BitConverter.ToInt32(wav, 24), 48000, "wake sound: 48 kHz");
            int peak = 0; bool allZero = true;
            for (int i = 44; i < wav.Length; i += 2) { int v = Math.Abs((int)BitConverter.ToInt16(wav, i)); if (v > peak) peak = v; if (v != 0) allZero = false; }
            Eq(peak, 1, "wake sound: peak is 1 LSB (about -90 dBFS)");
            Check(!allZero, "wake sound: not digital silence");

            Check(!AudioWake.Needed(null), "wake sound: not played without a result");
            {
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off) };
                var r = Run(Prof(true, 0x3F, false, 0, false, null), be);
                Check(r.Ok && AudioWake.Needed(r), "wake sound: played after a layout change");
            }
            {
                var be = new SimBackend { State = St(0x3F, 0x3F, 0x3F, Off) };
                var r = Run(Prof(true, 0x3F, false, 0, false, null), be);
                Check(!AudioWake.Needed(r), "wake sound: not played when nothing changed");
            }
        }

        static void SpeakerNamesTests()
        {
            // Every layout in the table lists exactly one name per speaker bit.
            foreach (var l in AudioFormat.Layouts)
            {
                Eq((uint)AudioFormat.SpeakerNames(l.Mask).Count, AudioFormat.PopCount(l.Mask),
                   "speaker names: " + l.Name + " has one name per speaker");
            }
            Eq(Names(0x3Fu), "front left, front right, centre, subwoofer, back left, back right",
               "speaker names: 5.1 back");
            Eq(Names(0x60Fu), "front left, front right, centre, subwoofer, side left, side right",
               "speaker names: 5.1 side");
            Check(Names(0x3Fu) != Names(0x60Fu), "speaker names: 5.1 back and 5.1 side differ");
            Check(Names(0x3Fu).Contains("back left") && Names(0x3Fu).Contains("back right") &&
                  !Names(0x3Fu).Contains("side left") && !Names(0x3Fu).Contains("side right"),
                  "speaker names: 5.1 back has back speakers only");
            Check(Names(0x60Fu).Contains("side left") && Names(0x60Fu).Contains("side right") &&
                  !Names(0x60Fu).Contains("back left") && !Names(0x60Fu).Contains("back right"),
                  "speaker names: 5.1 side has side speakers only");
            Eq(Names(0xFFu), "front left, front right, centre, subwoofer, back left, back right, front left-of-centre, front right-of-centre",
               "speaker names: 7.1 front-centre");
            Check(Names(0xFFu).Contains("front left-of-centre") && Names(0xFFu).Contains("front right-of-centre"),
                  "speaker names: 7.1 front-centre includes both extra front names");
            Eq(Names(0x63Fu), "front left, front right, centre, subwoofer, back left, back right, side left, side right",
               "speaker names: 7.1 surround");
            // Only the layouts Windows Speaker Setup offers are listed; 7.1 front-centre (0xFF) is known but hidden.
            Check(AudioFormat.Layouts.Where(l => l.Hidden).Select(l => l.Mask).SequenceEqual(new[] { 0xFFu }),
                  "layouts: only 7.1 front-centre (0xFF) is hidden");
            Check(AudioFormat.LayoutName(0xFF) == "7.1 (front-centre speakers)", "layouts: hidden 0xFF still has a name for saved profiles");
            Eq(Names(0x107u), "front left, front right, centre, back centre",
               "speaker names: Surround (4.0)");
            Eq(Names(0x3u | 0x8000u), Names(0x3u), "speaker names: unknown bit ignored");
            Eq(AudioFormat.SpeakerNames(0x8000u).Count, 0, "speaker names: only unknown bit lists nothing");
            Eq(AudioFormat.SpeakerNames(0u).Count, 0, "speaker names: empty mask lists nothing");
        }

        static void FullRangeOptions()
        {
            // Dropdown options -> saved fields.
            var p = Prof(true, 0x63F, false, 0x1234, false, null);
            AudioFormat.SetFullRangeOption(p, AudioFormat.FullRangeKeep);
            Check(!p.SetFullRange, "full-range option Keep: SetFullRange false");
            Eq(p.FullRangeMask, 0x1234u, "full-range option Keep: saved FullRangeMask left as is");

            AudioFormat.SetFullRangeOption(p, AudioFormat.FullRangeNone);
            Check(p.SetFullRange, "full-range option None: SetFullRange true");
            Eq(p.FullRangeMask, 0u, "full-range option None: FullRangeMask 0");

            AudioFormat.SetFullRangeOption(p, AudioFormat.FullRangeFrontOnly);
            Check(p.SetFullRange, "full-range option Front only: SetFullRange true");
            Eq(p.FullRangeMask, 0x3u, "full-range option Front only: FullRangeMask 0x3");

            AudioFormat.SetFullRangeOption(p, AudioFormat.FullRangeFrontAndSurround);
            Check(p.SetFullRange, "full-range option Front and surround: SetFullRange true");
            Eq(p.FullRangeMask, 0x633u, "full-range option Front and surround: FullRangeMask 0x633");

            // Saved fields (including old Custom masks) -> dropdown option.
            Eq(AudioFormat.FullRangeOption(Prof(true, 0x63F, false, 0x3, false, null), 0x63F), AudioFormat.FullRangeKeep,
               "full-range option from profile: SetFullRange false shows Keep");
            Eq(AudioFormat.FullRangeOption(Prof(true, 0x63F, true, 0x0, false, null), 0x63F), AudioFormat.FullRangeNone,
               "full-range option from old Custom mask 0x0 shows None");
            Eq(AudioFormat.FullRangeOption(Prof(true, 0x63F, true, 0x3, false, null), 0x63F), AudioFormat.FullRangeFrontOnly,
               "full-range option from old Custom mask 0x3 shows Front only");
            Eq(AudioFormat.FullRangeOption(Prof(true, 0x63F, true, 0x633, false, null), 0x63F), AudioFormat.FullRangeFrontAndSurround,
               "full-range option from old Custom mask 0x633 on 7.1 shows Front and surround");
            Eq(AudioFormat.FullRangeOption(Prof(true, 0x3F, true, 0x633, false, null), 0x3F), AudioFormat.FullRangeFrontAndSurround,
               "full-range option 0x633 on 5.1 back shows Front and surround");
            Eq(AudioFormat.FullRangeOption(Prof(true, 0x3, true, 0x633, false, null), 0x3), AudioFormat.FullRangeFrontOnly,
               "full-range option 0x633 on stereo shows Front only");
            Eq(AudioFormat.FullRangeOption(Prof(true, 0x3, true, 0x3, false, null), 0x3), AudioFormat.FullRangeFrontOnly,
               "full-range option 0x3 on stereo shows Front only");

            // Option "Front and surround" only listed when the layout has surround bits.
            Check(AudioFormat.HasSurroundFullRange(0x63F), "surround full-range listed for 7.1");
            Check(AudioFormat.HasSurroundFullRange(0x60F), "surround full-range listed for 5.1 side");
            Check(AudioFormat.HasSurroundFullRange(0x3F), "surround full-range listed for 5.1 back");
            Check(!AudioFormat.HasSurroundFullRange(0x3), "surround full-range hidden for stereo");
            Check(!AudioFormat.HasSurroundFullRange(0x4), "surround full-range hidden for mono");

            // Saved 0x633 on stereo shows Front only and applies front only without rewriting the saved mask.
            {
                var stereo = Prof(true, 0x3, true, 0x633, false, null);
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off) };
                var r = Run(stereo, be);
                Check(r.Ok, "saved 0x633 on stereo applies ok");
                Eq(r.Plan.FullRangeTarget, 0x3u, "saved 0x633 on stereo applies front only");
                Eq(be.Calls.Count, 0, "saved 0x633 on stereo already matching writes nothing");
                Eq(stereo.FullRangeMask, 0x633u, "saved 0x633 on stereo keeps saved mask until dropdown changes");
            }
        }

        static void IgnoredWhenChannelsOff()
        {
            // Full-range alone (SetChannels false) is ignored: no overrides, zero writes.
            {
                var p = Prof(false, 0, true, 0x3, false, null);
                Check(!AudioFormat.HasOverrides(p), "SetFullRange alone: HasOverrides false");
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Check(!r.AnythingRequested, "SetFullRange alone: AnythingRequested false");
                Eq(be.Calls.Count, 0, "SetFullRange alone: zero writes");
                Eq(AudioFormat.Plan(p, St(0x63F, 0x63F, 0x63F, Off), SimBackend.MakeCaps()).Steps.Count, 0,
                   "SetFullRange alone: planner has no steps");
            }
            // Spatial + full-range with SetChannels false: full-range ignored, spatial still applied.
            {
                var p = Prof(false, 0, true, 0x3, true, Off);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT) };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'D', "spatial + SetFullRange without channels is rule D");
                Check(r.Ok, "spatial + SetFullRange without channels succeeds");
                Check(!be.Calls.Any(c => c.StartsWith("masks:")), "spatial + SetFullRange without channels does not write full-range");
                Eq(be.State.FullRange, 0x63Fu, "spatial + SetFullRange without channels keeps full-range");
            }
            // FullyMatches ignores SetFullRange when SetChannels is false.
            {
                var p = new Profile {
                    Name = "P", AudioId = "{0.0.0.00000000}.{test}", AudioName = "LG TV",
                    SetChannels = false, SetFullRange = true, FullRangeMask = 0x633,
                    SetSpatial = true, SpatialFormat = AtmosHT
                };
                p.Displays = new List<DisplaySetting> {
                    new DisplaySetting { DevicePath = "P", Name = "Desk", Width = 1920, Height = 1080, X = 0, Y = 0, Hz = 60, RefreshHz = 60, HdrSupported = false, Hdr = "keep" }
                };
                var audio = new AudioDevice { Id = "{0.0.0.00000000}.{test}", Name = "LG TV", Active = true, IsDefault = true };
                var live = new List<LiveDisplay> {
                    new LiveDisplay { Name = "Desk", DevicePath = "P", Active = true, Available = true, Width = 1920, Height = 1080, X = 0, Y = 0, Hz = 60, Rate = 60, HdrSupported = false }
                };
                Check(Switcher.FullyMatches(p, live, audio, St(0x63F, 0x63F, 0x3, AtmosHT)),
                      "FullyMatches ignores SetFullRange when SetChannels is false");
            }
        }

        static void SnapshotCapture()
        {
            // Snapshot with spatial Off captures channels and full-range.
            {
                var p = new Profile { Name = "Snap" };
                AudioFormat.ApplySnapshotAudio(p, St(0x63F, 0x63F, 0x63F, Off));
                Check(p.SetSpatial, "snapshot spatial Off: SetSpatial true");
                Eq(p.SpatialFormat, Off, "snapshot spatial Off: SpatialFormat Off");
                Check(p.SetChannels, "snapshot spatial Off: SetChannels true");
                Eq(p.ChannelMask, 0x63Fu, "snapshot spatial Off: ChannelMask 0x63F");
                Check(p.SetFullRange, "snapshot spatial Off: SetFullRange true");
                Eq(p.FullRangeMask, 0x63Fu, "snapshot spatial Off: FullRangeMask 0x63F");
            }
            // Snapshot with a spatial mode on and Speaker Setup on the mode's layout captures the layout too.
            {
                var p = new Profile { Name = "SnapMode" };
                AudioFormat.ApplySnapshotAudio(p, St(0x63F, 0x63F, 0x63F, AtmosHT));
                Check(p.SetSpatial, "snapshot spatial mode: SetSpatial true");
                Eq(p.SpatialFormat, AtmosHT, "snapshot spatial mode: SpatialFormat Atmos");
                Check(p.SetChannels, "snapshot spatial mode on its own layout: SetChannels true");
                Eq(p.ChannelMask, 0x63Fu, "snapshot spatial mode on its own layout: ChannelMask 0x63F");
                Check(p.SetFullRange, "snapshot spatial mode on its own layout: SetFullRange true");
                Eq(p.FullRangeMask, 0x63Fu, "snapshot spatial mode on its own layout: FullRangeMask 0x63F");
            }
            // Spatial mode on but Speaker Setup on another layout: only the mode is saved (can't restore that pair).
            {
                var p = new Profile { Name = "SnapModeOdd" };
                AudioFormat.ApplySnapshotAudio(p, St(0x63F, 0x3, 0x63F, AtmosHT));
                Check(p.SetSpatial && p.SpatialFormat == AtmosHT, "snapshot mode with other layout: spatial saved");
                Check(!p.SetChannels && !p.SetFullRange, "snapshot mode with other layout: no channels or full-range");
            }
            // Playnite round trip on the LG TV: 7.1 + Atmos HT -> game sets stereo (Atmos turned off) -> restore.
            {
                var snap = new Profile { Name = "Before game" };
                AudioFormat.ApplySnapshotAudio(snap, St(0x63F, 0x63F, 0x63F, AtmosHT));
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT) };
                var game = Run(Prof(true, 0x3, false, 0, false, null), be);
                Check(game.Ok && be.State.FormatMask == 0x3u && be.State.ActiveSpatial == Off, "round trip: game switch to stereo turns Atmos off");
                var back = Run(snap, be);
                Check(back.Ok, "round trip: restore succeeds");
                Eq(be.State.ActiveSpatial, AtmosHT, "round trip: Atmos HT back on");
                Eq(be.State.FormatMask, 0x63Fu, "round trip: format back to 7.1");
                Eq(be.State.PhysicalSpeakers, 0x63Fu, "round trip: Speaker Setup back to 7.1");
                Eq(be.State.FullRange, 0x63Fu, "round trip: full-range back as it was");
            }
        }

        static void FullRangeGroupBits()
        {
            // LG TV starts at FullRange 0x63F (includes centre 0x4 and LFE 0x8, which are never full-range groups).
            // Custom front+surround at 7.1 leaves 0x63F unchanged and writes nothing.
            {
                var p = Prof(true, 0x63F, true, 0x633, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Check(r.Ok, "full-range 7.1 front+surround: ok");
                Eq(be.Calls.Count, 0, "full-range 7.1 front+surround leaves 0x63F unchanged (no write)");
                Eq(be.State.FullRange, 0x63Fu, "full-range 7.1 front+surround keeps 0x63F");
            }
            // Custom front-only at 7.1 writes only group bits: keeps 0x4/0x8, clears 0x630 -> 0x00F.
            {
                var p = Prof(true, 0x63F, true, 0x3, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Check(r.Ok, "full-range 7.1 front-only: ok");
                Check(!be.Calls.Any(c => c.StartsWith("format:")), "full-range 7.1 front-only does not rewrite format");
                Check(be.Calls.Any(c => c == "masks:p=-,f=0xF"), "full-range 7.1 front-only writes 0xF (keeps 0x4/0x8, clears 0x630)");
                Eq(be.State.FullRange, 0xFu, "full-range 7.1 front-only final 0xF");
            }
            // Full-range only (no channels toggle) is ignored now.
            {
                var p = Prof(false, 0, true, 0x3, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Eq(be.Calls.Count, 0, "full-range only at 7.1 without channels: zero writes");
                Eq(be.State.FullRange, 0x63Fu, "full-range only at 7.1 without channels: FullRange unchanged");
            }
            // Custom front+surround at 5.1 side leaves 0x63F? Group bits for 5.1 side do not include back surround 0x30,
            // so those stay as Windows had them while 0x603 is set.
            {
                var p = Prof(true, 0x60F, true, 0x603, false, null);
                var be = new SimBackend { State = St(0x60F, 0x60F, 0x60F, Off) };
                var r = Run(p, be);
                Check(r.Ok, "full-range 5.1 side front+surround: ok");
                Eq(be.Calls.Count, 0, "full-range 5.1 side front+surround leaves 0x60F unchanged (no write)");
            }
            // Previous-setup snapshot: raw 0x63F captured, restored through the same rules (no write), FullyMatches.
            {
                var p = Prof(true, 0x63F, true, 0x63F, true, Off);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Check(r.Ok, "snapshot raw 0x63F restore: ok");
                Eq(be.Calls.Count, 0, "snapshot raw 0x63F restore writes nothing");

                var audio = new AudioDevice { Id = "{0.0.0.00000000}.{test}", Name = "LG TV", Active = true, IsDefault = true };
                var live = new List<LiveDisplay> {
                    new LiveDisplay { Name = "Desk", DevicePath = "P", Active = true, Available = true, Width = 1920, Height = 1080, X = 0, Y = 0, Hz = 60, Rate = 60, HdrSupported = false }
                };
                p.Hotkey = "";
                p.Displays = new List<DisplaySetting> {
                    new DisplaySetting { DevicePath = "P", Name = "Desk", Width = 1920, Height = 1080, X = 0, Y = 0, Hz = 60, RefreshHz = 60, HdrSupported = false, Hdr = "keep" }
                };
                Check(Switcher.FullyMatches(p, live, audio, St(0x63F, 0x63F, 0x63F, Off)),
                      "FullyMatches: snapshot raw FullRange 0x63F matches actual 0x63F");
                Check(!Switcher.FullyMatches(p, live, audio, St(0x63F, 0x63F, 0x3, Off)),
                      "FullyMatches: snapshot raw 0x63F does not match when front full-range bit is cleared");

                var frOnly = Prof(false, 0, true, 0x63F, false, null);
                frOnly.Hotkey = "";
                frOnly.Displays = p.Displays;
                Check(Switcher.FullyMatches(frOnly, live, audio, St(0x63F, 0x63F, 0x63F, Off)),
                      "FullyMatches: full-range-only profile matches actual 0x63F");
                Check(Switcher.FullyMatches(frOnly, live, audio, St(0x63F, 0x63F, 0x3, Off)),
                      "FullyMatches: full-range-only profile ignores full-range when SetChannels is false");
            }
            // Rollback restores the exact pre value including non-group bits.
            {
                var p = Prof(true, 0x63F, true, 0x3, true, AtmosHT);
                var pre = St(0x3, 0x3, 0x63F, Sonic);
                var be = new SimBackend { State = pre.Clone(), FailSpatialFor = AtmosHT };
                var r = Run(p, be);
                Check(r.RolledBack, "rollback with 0x63F pre value: rolled back");
                Eq(be.State.FullRange, 0x63Fu, "rollback restores exact pre FullRange 0x63F");
            }
        }

        static void ZeroWrites()
        {
            var p = Prof(false, 0, false, 0, false, null);
            var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off) };
            var r = Run(p, be);
            Eq(be.Calls.Count, 0, "zero writes when all toggles unchecked");
            Check(!r.AnythingRequested, "all unchecked: AnythingRequested false");
        }

        static void Rules()
        {
            // Rule A: both channels and spatial Off (spatial Off first, then layout, then masks/full-range).
            {
                var p = Prof(true, 0x60F, true, 0x3, true, Off);
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Sonic) };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'A', "rule A selected");
                Check(r.Ok, "rule A succeeds");
                Check(be.Calls.Count >= 3 && be.Calls[0] == "spatial:" + Off, "rule A writes spatial Off first");
                Eq(be.Calls[1], "format:0x60F", "rule A then writes layout format");
                Check(be.Calls.Any(c => c.StartsWith("masks:")), "rule A then writes masks");
                Eq(be.State.ActiveSpatial, Off, "rule A final spatial Off");
                Eq(be.State.FormatMask, 0x60Fu, "rule A final format 0x60F");
                Eq(be.State.PhysicalSpeakers, 0x60Fu, "rule A final PhysicalSpeakers 0x60F");
                Eq(be.State.FullRange, 0xFu, "rule A final full-range 0xF (front group set, centre/LFE 0x4/0x8 kept)");
            }

            // Rule A from Atmos HT already at 7.1, only spatial differs (the TV only profile with spatial Off).
            // Turning Atmos off drops the TV to 2ch, so the layout has to be set again afterwards.
            {
                var p = Prof(true, 0x63F, true, 0x633, true, Off);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT, 192000), SpatialOffResetsFormat = true };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'A', "atmos off at 7.1: rule A");
                Check(r.Ok, "atmos off at 7.1: succeeds");
                Check(!r.RolledBack, "atmos off at 7.1: no rollback");
                Eq(be.Calls[0], "spatial:" + Off, "atmos off at 7.1: spatial Off first");
                Eq(be.Calls[1], "format:0x63F", "atmos off at 7.1: 7.1 set again after Windows dropped to stereo");
                Eq(be.State.ActiveSpatial, Off, "atmos off at 7.1: final spatial Off");
                Eq(be.State.FormatMask, 0x63Fu, "atmos off at 7.1: final format 7.1");
                Check(AudioWake.Needed(r), "atmos off at 7.1: wake sound plays");
            }
            // Same, but Windows keeps 7.1 when the mode goes off: no format write.
            {
                var p = Prof(true, 0x63F, true, 0x633, true, Off);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT) };
                var r = Run(p, be);
                Check(r.Ok, "atmos off, format kept: succeeds");
                Check(!be.Calls.Any(c => c.StartsWith("format:")), "atmos off, format kept: no format write");
                Eq(be.State.ActiveSpatial, Off, "atmos off, format kept: final spatial Off");
            }
            // Channels only (spatial unticked), Atmos on at 7.1, PhysicalSpeakers differ -> Atmos stays, speakers fixed.
            {
                var p = Prof(true, 0x63F, false, 0, false, null);
                var be = new SimBackend { State = St(0x63F, 0x3, 0x3, AtmosHT), SpatialOffResetsFormat = true };
                var r = Run(p, be);
                Check(r.Ok, "unticked spatial at 7.1: succeeds");
                Eq(be.State.ActiveSpatial, AtmosHT, "unticked spatial at 7.1: Atmos left on");
                Eq(be.State.PhysicalSpeakers, 0x63Fu, "unticked spatial at 7.1: speakers 7.1");
            }
            // Channels only to 5.1 while Atmos HT is on -> forced off, then 5.1 even though Windows dropped to stereo.
            {
                var p = Prof(true, 0x60F, false, 0, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT, 192000), SpatialOffResetsFormat = true };
                var r = Run(p, be);
                Check(r.Ok, "forced off to 5.1: succeeds");
                Eq(be.State.ActiveSpatial, Off, "forced off to 5.1: spatial Off");
                Eq(be.State.FormatMask, 0x60Fu, "forced off to 5.1: format 5.1");
            }

            // Rule B: both enabled, spatial mode, matching layout (7.1 + Atmos HT).
            {
                var p = Prof(true, 0x63F, true, 0x633, true, AtmosHT);
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off) };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'B', "rule B selected");
                Check(r.Ok, "rule B 7.1 + Atmos HT succeeds");
                Eq(be.State.ActiveSpatial, AtmosHT, "rule B final spatial Atmos HT");
                Eq(be.State.FormatMask, 0x63Fu, "rule B final format 0x63F");
                Eq(be.State.PhysicalSpeakers, 0x63Fu, "rule B final PhysicalSpeakers 0x63F");
                Eq(be.State.FullRange, 0x63Fu, "rule B final full-range keeps centre/LFE 0x4/0x8 (0x63F)");
                Check(r.Logs.Any(l => l.Contains("Windows outputs 8 channels while Dolby Atmos for Home Theater is on.")),
                      "rule B logs imposed channel count");
            }

            // Rule B success with Keep full-range preserving shared speakers (front-only at 5.1 side -> 7.1 + Atmos).
            {
                var p = Prof(true, 0x63F, false, 0, true, AtmosHT);
                var be = new SimBackend { State = St(0x60F, 0x60F, 0x3, Off) };
                var r = Run(p, be);
                Check(r.Ok, "rule B Keep shared full-range succeeds");
                Eq(be.State.ActiveSpatial, AtmosHT, "rule B Keep final spatial");
                Eq(be.State.FormatMask, 0x63Fu, "rule B Keep final format");
                Eq(be.State.FullRange, 0x33u, "rule B Keep preserves front full-range and keeps new bits Windows had");
                Check(be.Calls.Any(c => c.StartsWith("masks:") && c.Contains("f=0x33")), "rule B Keep wrote corrected shared full-range");
            }

            // Rule B: 2.0 + Sonic works.
            {
                var p = Prof(true, 0x3, true, 0x3, true, Sonic);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Check(r.Ok, "rule B 2.0 + Sonic succeeds");
                Eq(be.State.ActiveSpatial, Sonic, "rule B Sonic final spatial");
                Eq(be.State.FormatMask, 0x3u, "rule B Sonic final format 0x3");
                Eq(be.State.PhysicalSpeakers, 0x3u, "rule B Sonic final PhysicalSpeakers 0x3");
                Eq(be.State.FullRange, 0x3u, "rule B Sonic final full-range 0x3");
            }

            // Rule C: only channels, spatial Off -> layout write, verify spatial still Off.
            {
                var p = Prof(true, 0x3F, false, 0, false, null);
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off) };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'C', "rule C selected");
                Check(r.Ok, "rule C succeeds (spatial Off)");
                Eq(be.State.FormatMask, 0x3Fu, "rule C final format 0x3F");
                Eq(be.State.PhysicalSpeakers, 0x3Fu, "rule C final PhysicalSpeakers 0x3F");
                Eq(be.State.ActiveSpatial, Off, "rule C spatial stays Off");
            }

            // Rule C: only channels with Keep -> shared full-range preserved (custom front-only at 7.1 -> 5.1 side).
            {
                var p = Prof(true, 0x60F, false, 0, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x3, Off) };
                var r = Run(p, be);
                Check(r.Ok, "rule C Keep full-range succeeds");
                Eq(be.State.FormatMask, 0x60Fu, "rule C Keep final format 0x60F");
                Eq(be.State.FullRange, 0x3u, "rule C Keep keeps front full-range only");
                Check(be.Calls.Any(c => c.StartsWith("masks:") && c.Contains("f=0x3")), "rule C Keep corrected shared full-range");
                Eq(be.State.ActiveSpatial, Off, "rule C Keep spatial stays Off");
            }

            // Rule C: layout already in effect -> no format write, only full-range via SetPropertyValue.
            {
                var p = Prof(true, 0x63F, true, 0x3, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Check(r.Ok, "rule C in-effect full-range succeeds");
                Check(!be.Calls.Any(c => c.StartsWith("format:")), "rule C in-effect does not rewrite format");
                Eq(be.State.FullRange, 0xFu, "rule C in-effect sets front full-range and keeps centre/LFE (0xF)");
                Eq(be.State.ActiveSpatial, Off, "rule C in-effect spatial stays Off");
            }

            // Rule C: spatial mode owns same imposed mask -> write masks only, keep mode on.
            {
                var p = Prof(true, 0x3, false, 0, false, null);
                var be = new SimBackend { State = St(0x3, 0x60F, 0x3, Sonic) };
                var r = Run(p, be);
                Check(r.Ok, "rule C mode-same-mask succeeds");
                Check(!be.Calls.Any(c => c.StartsWith("format:") || c.StartsWith("spatial:")), "rule C mode-same-mask writes masks only");
                Eq(be.State.PhysicalSpeakers, 0x3u, "rule C mode-same-mask fixes PhysicalSpeakers");
                Eq(be.State.ActiveSpatial, Sonic, "rule C mode-same-mask keeps Sonic on");
            }

            // Channels only, a spatial mode is on that can't stay with the layout -> the profile still switches:
            // spatial Off first, then the layout (Rule A order), with a log line saying spatial was turned off.
            {
                var p = Prof(true, 0x60F, true, 0x603, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT) };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'A', "channels-only with mode on uses the spatial-Off-first order");
                Check(r.Ok, "channels-only with mode on succeeds");
                Check(r.Problems.Count == 0, "channels-only with mode on reports no problem");
                Check(be.Calls.Count > 0 && be.Calls[0].StartsWith("spatial:"), "channels-only with mode on turns spatial off first");
                Eq(be.State.ActiveSpatial, Off, "channels-only with mode on ends with spatial Off");
                Eq(be.State.FormatMask, 0x60Fu, "channels-only with mode on final format 0x60F");
                Eq(be.State.PhysicalSpeakers, 0x60Fu, "channels-only with mode on final PhysicalSpeakers 0x60F");
                Check(r.Logs.Any(l => l.Contains("Dolby Atmos for Home Theater turned off")), "channels-only with mode on logs that spatial was turned off");
            }

            // Channels only, mode on, layout already in effect -> nothing written, mode stays on.
            {
                var p = Prof(true, 0x63F, false, 0, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT) };
                var r = Run(p, be);
                Eq(be.Calls.Count, 0, "channels-only with mode on and layout in effect writes nothing");
                Eq(be.State.ActiveSpatial, AtmosHT, "channels-only with mode on and layout in effect keeps the mode");
            }

            // Rule D: spatial only, Off -> Atmos HT; physical/full-range unchanged; format owned by mode.
            {
                var p = Prof(false, 0, false, 0, true, AtmosHT);
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off) };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'D', "rule D selected");
                Check(r.Ok, "rule D mode on succeeds");
                Eq(be.State.ActiveSpatial, AtmosHT, "rule D mode on final spatial");
                Eq(be.State.FormatMask, 0x63Fu, "rule D mode on format owned by mode");
                Eq(be.State.PhysicalSpeakers, 0x3u, "rule D mode on keeps PhysicalSpeakers");
                Eq(be.State.FullRange, 0x3u, "rule D mode on keeps FullRange");
                Check(be.Calls.Count == 1 && be.Calls[0] == "spatial:" + AtmosHT, "rule D mode on writes only spatial");
                Check(r.Logs.Any(l => l.Contains("Windows outputs 8 channels while Dolby Atmos for Home Theater is on.")),
                      "rule D logs mode channel count");
            }

            // Rule D: already S -> nothing.
            {
                var p = Prof(false, 0, false, 0, true, AtmosHT);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT) };
                var r = Run(p, be);
                Eq(be.Calls.Count, 0, "rule D already matching writes nothing");
                Check(r.Ok, "rule D already matching ok");
            }

            // Rule D: Off from a mode restores speaker layout to pre.PhysicalSpeakers.
            {
                var p = Prof(false, 0, false, 0, true, Off);
                var be = new SimBackend { State = St(0x3, 0x60F, 0x3, Sonic) };
                var r = Run(p, be);
                Check(r.Ok, "rule D Off restores layout succeeds");
                Eq(be.State.ActiveSpatial, Off, "rule D Off final spatial Off");
                Eq(be.State.FormatMask, 0x60Fu, "rule D Off restores format to pre.PhysicalSpeakers 0x60F");
                Eq(be.State.PhysicalSpeakers, 0x60Fu, "rule D Off keeps PhysicalSpeakers 0x60F");
                Eq(be.State.FullRange, 0x3u, "rule D Off restores FullRange after format write");
            }

            // Rule D: Off from Atmos HT where pre.Physical = imposed 0x63F -> no extra format write.
            {
                var p = Prof(false, 0, false, 0, true, Off);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x3, AtmosHT) };
                var r = Run(p, be);
                Check(r.Ok, "rule D Off from Atmos succeeds");
                Eq(be.State.ActiveSpatial, Off, "rule D Off from Atmos final spatial Off");
                Eq(be.State.FormatMask, 0x63Fu, "rule D Off from Atmos format stays 0x63F");
                Eq(be.State.FullRange, 0x3u, "rule D Off from Atmos keeps full-range 0x3");
            }

            // Rule D: Off from a mode whose pre.PhysicalSpeakers is not a supported layout -> warn, no restore.
            {
                var p = Prof(false, 0, false, 0, true, Off);
                var caps = SimBackend.MakeCaps(0x3, 0x63F);
                var be = new SimBackend { State = St(0x3, 0x60F, 0x3, Sonic), Options = caps };
                var r = Run(p, be);
                Check(r.Problems.Any(x => x.Contains("not a supported speaker layout") || x.Contains("was not restored") || x.Contains("not restored")),
                      "rule D unsupported restore layout warns");
                Eq(be.State.ActiveSpatial, Off, "rule D unsupported restore still turns spatial Off");
                Check(!be.Calls.Any(c => c.StartsWith("format:")), "rule D unsupported restore does not format write");
            }

            // Rule E (full-range only without channels) is unreachable from saved profiles: ignored, zero writes.
            {
                var p = Prof(false, 0, true, 0x3, false, null);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Eq(be.Calls.Count, 0, "rule E unreachable: SetFullRange without SetChannels writes nothing");
                Check(r.Plan == null || r.Plan.Steps.Count == 0, "rule E unreachable: no plan steps");
                Eq(be.State.PhysicalSpeakers, 0x63Fu, "rule E unreachable: PhysicalSpeakers unchanged");
                Eq(be.State.FormatMask, 0x63Fu, "rule E unreachable: format unchanged");
                Eq(be.State.ActiveSpatial, Off, "rule E unreachable: spatial unchanged");
            }

            // Spatial Off without channels: full-range is ignored, spatial still restored.
            {
                var p = Prof(false, 0, true, 0x3, true, Off);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, AtmosHT) };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'D', "spatial Off + SetFullRange without channels is rule D");
                Check(r.Ok, "spatial Off + SetFullRange without channels succeeds");
                Eq(be.State.ActiveSpatial, Off, "spatial Off final spatial Off");
                Eq(be.State.FormatMask, 0x63Fu, "spatial Off restores layout 0x63F");
                Eq(be.State.FullRange, 0x63Fu, "spatial Off without channels keeps FullRange 0x63F");
            }
        }

        static void Conflicts()
        {
            // 5.1 side + Atmos HT
            {
                var p = Prof(true, 0x60F, false, 0, true, AtmosHT);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Eq(r.Plan.Rule, 'B', "conflict 5.1 side + Atmos is rule B");
                Check(r.Plan.Conflicts.Count == 1, "conflict 5.1 side + Atmos produced");
                Eq(r.Plan.Conflicts[0],
                   "5.1 Surround (side speakers) can't stay set while Dolby Atmos for Home Theater is on: Windows switches the output to 7.1. Pick 7.1 or turn spatial audio off.",
                   "conflict 5.1 side + Atmos exact message");
                Eq(be.Calls.Count, 0, "conflict 5.1 side + Atmos writes nothing");
                Check(!r.Ok, "conflict result not ok");
            }
            // 5.1 back + Atmos HT
            {
                var p = Prof(true, 0x3F, false, 0, true, AtmosHT);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Eq(be.Calls.Count, 0, "conflict 5.1 back + Atmos writes nothing");
                Check(r.Plan.Conflicts.Count == 1 && r.Plan.Conflicts[0].StartsWith("5.1 (back speakers) can't stay set while Dolby Atmos for Home Theater is on"),
                      "conflict 5.1 back + Atmos message");
            }
            // 5.1 side + Sonic
            {
                var p = Prof(true, 0x60F, false, 0, true, Sonic);
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off) };
                var r = Run(p, be);
                Eq(be.Calls.Count, 0, "conflict 5.1 side + Sonic writes nothing");
                Check(r.Plan.Conflicts.Count == 1 && r.Plan.Conflicts[0].Contains("5.1 Surround (side speakers) can't stay set while Windows Sonic for Headphones is on: Windows switches the output to Stereo (2.0). Pick Stereo (2.0) or turn spatial audio off."),
                      "conflict 5.1 side + Sonic exact message");
            }
            // Stereo + Atmos HT (handoff example)
            {
                var p = Prof(true, 0x3, false, 0, true, AtmosHT);
                var be = new SimBackend { State = St(0x63F, 0x63F, 0x63F, Off) };
                var r = Run(p, be);
                Eq(r.Plan.Conflicts.Count == 1 ? r.Plan.Conflicts[0] : "",
                   "Stereo (2.0) can't stay set while Dolby Atmos for Home Theater is on: Windows switches the output to 7.1. Pick 7.1 or turn spatial audio off.",
                   "conflict stereo + Atmos exact handoff message");
                Eq(be.Calls.Count, 0, "conflict stereo + Atmos writes nothing");
            }
        }

        static void UnavailableAndMissing()
        {
            // Unavailable saved mode: stays saved, warned, nothing changed.
            {
                var p = Prof(false, 0, false, 0, true, DtsXUltra);
                var be = new SimBackend { State = St(0x60F, 0x60F, 0x3, Off), Options = SimBackend.MakeCaps(0x3, 0x3F, 0x60F, 0x63F) };
                var r = Run(p, be);
                Eq(be.Calls.Count, 0, "unavailable spatial mode: zero writes");
                Check(r.Problems.Any(x => x.Contains("DTS:X Ultra") && x.Contains("not available")), "unavailable spatial mode: warned by name");
                Eq(p.SpatialFormat, DtsXUltra, "unavailable spatial mode: saved value kept");
            }
            // Unavailable saved layout: stays saved, warned, nothing changed.
            {
                var p = Prof(true, 0x107, false, 0, false, null);
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off), Options = SimBackend.MakeCaps(0x3, 0x3F, 0x60F, 0x63F) };
                var r = Run(p, be);
                Eq(be.Calls.Count, 0, "unavailable saved layout: zero writes");
                Check(r.Problems.Any(x => x.Contains("Surround (4.0)") && x.Contains("not supported")), "unavailable saved layout: warned by name");
                Eq(p.ChannelMask, 0x107u, "unavailable saved layout: saved value kept");
            }
            // Missing/inactive/not-default output and Don't change skip with warnings.
            {
                var p = Prof(true, 0x3, false, 0, false, null);
                var be = new SimBackend { State = St(0x3, 0x3, 0x3, Off) };
                Eq(AudioFormat.SkipReason(p, null, false), "Audio channels/spatial skipped: sound output 'LG TV' not available",
                   "missing output skip warning");
                Eq(AudioFormat.SkipReason(p, new AudioDevice { Id = "x", Name = "LG TV", Active = true }, false),
                   "Audio channels/spatial skipped: sound output 'LG TV' not available",
                   "output failed to become default skip warning");
                Eq(AudioFormat.SkipReason(p, new AudioDevice { Id = "x", Name = "LG TV", Active = false }, false),
                   "Audio channels/spatial skipped: sound output 'LG TV' not available",
                   "inactive output skip warning");
                var noOut = Prof(true, 0x3, false, 0, false, null, null);
                Eq(noOut.AudioName, null, "don't-change profile has no audio name");
                Check((AudioFormat.SkipReason(noOut, null, false) ?? "").Contains("Don't change"), "don't-change with overrides skipped with warning");
                Eq(be.Calls.Count, 0, "missing output path made no writes");
            }
        }

        static void Rollback()
        {
            // Partial failure: layout applied, spatial set fails (license) -> rollback to pre, report status.
            {
                var p = Prof(true, 0x63F, true, 0x633, true, AtmosHT);
                var pre = St(0x3, 0x3, 0x3, Sonic);
                var be = new SimBackend { State = pre.Clone(), FailSpatialFor = AtmosHT, SpatialFailureStatus = "LicenseNotValidForAudioEndpoint" };
                var r = Run(p, be);
                Check(r.RolledBack, "rollback after spatial status failure: rolled back");
                Check(!r.RollbackFailed, "rollback after spatial status failure: no rollback failure");
                Eq(be.State.FormatMask, 0x3u, "rollback restores format mask 0x3");
                Eq(be.State.PhysicalSpeakers, 0x3u, "rollback restores PhysicalSpeakers 0x3");
                Eq(be.State.FullRange, 0x3u, "rollback restores FullRange 0x3");
                Eq(be.State.ActiveSpatial, Sonic, "rollback restores spatial pre GUID Sonic");
                Check(r.Problems.Any(x => x.Contains("LicenseNotValidForAudioEndpoint")), "spatial failure warning names status");
                Check(r.Problems.Any(x => x.Contains("Audio settings conflict:")), "rule B mismatch reports conflict");
                Check(be.Calls.Any(c => c == "spatial:" + Sonic), "rollback restores pre spatial GUID");
                Check(r.Logs.Any(l => l.Contains("Rolling back audio settings...")), "rollback logged");
            }
            // Rollback failure reporting when restoring masks keeps failing.
            {
                var p = Prof(true, 0x63F, false, 0, true, AtmosHT);
                var pre = St(0x3, 0x3, 0x3, Off);
                var be = new SimBackend { State = pre.Clone(), FailMasks = true };
                var r = Run(p, be);
                Check(r.RollbackFailed, "rollback failure detected when masks cannot be restored");
                Check(r.Problems.Any(x => x.StartsWith("Rollback failed:")), "rollback failure message prefix");
                Check(r.Problems.Any(x => x.Contains("Rollback failed:") && x.Contains("FullRangeSpeakers")), "rollback failure names FullRangeSpeakers left");
            }
            // First masks write succeeds (layout), then rollback masks writes fail -> report what is left.
            {
                var p = Prof(true, 0x63F, false, 0, true, AtmosHT);
                var pre = St(0x3, 0x3, 0x3, Off);
                var be = new SimBackend { State = pre.Clone(), FailSpatial = true, FailMasksAfter = 1 };
                var r = Run(p, be);
                Check(r.RollbackFailed, "rollback failure detected when rollback masks fail");
                Check(r.Problems.Any(x => x.Contains("Rollback failed:") && x.Contains("PhysicalSpeakers")), "rollback failure names PhysicalSpeakers left after partial masks failure");
                Check(r.Problems.Any(x => x.Contains("Rollback failed:") && x.Contains("FullRangeSpeakers")), "rollback failure names FullRangeSpeakers left after partial masks failure");
            }
            // Rule A partial masks failure -> rollback restored format and spatial.
            {
                var p = Prof(true, 0x60F, true, 0x3, true, Off);
                var pre = St(0x3, 0x3, 0x3, Sonic);
                var be = new SimBackend { State = pre.Clone(), FailMasks = true };
                var r = Run(p, be);
                Check(r.RollbackFailed, "rule A masks failure rollback reports failure");
                Check(r.Problems.Any(x => x.StartsWith("Rollback failed:")), "rule A rollback failure reported");
            }
        }

        static void FullyMatchesTests()
        {
            var audio = new AudioDevice { Id = "{0.0.0.00000000}.{test}", Name = "LG TV", Active = true, IsDefault = true };
            var live = new List<LiveDisplay> {
                new LiveDisplay { Name = "Desk", DevicePath = "P", Active = true, Available = true, Width = 1920, Height = 1080, X = 0, Y = 0, Hz = 60, Rate = 60, HdrSupported = false }
            };
            Func<Profile> baseProf = () => {
                var p = new Profile { Name = "P", AudioId = audio.Id, AudioName = audio.Name };
                p.Displays = new List<DisplaySetting> {
                    new DisplaySetting { DevicePath = "P", Name = "Desk", Width = 1920, Height = 1080, X = 0, Y = 0, Hz = 60, RefreshHz = 60, HdrSupported = false, Hdr = "keep" }
                };
                return p;
            };
            var pSide = baseProf(); pSide.SetChannels = true; pSide.ChannelMask = 0x60F;
            var pBack = baseProf(); pBack.SetChannels = true; pBack.ChannelMask = 0x3F;
            var stSide = St(0x60F, 0x60F, 0x3, Off);
            Check(Switcher.FullyMatches(pSide, live, audio, stSide), "FullyMatches: 5.1 side active");
            Check(!Switcher.FullyMatches(pBack, live, audio, stSide), "FullyMatches: 5.1 back is not active while 5.1 side is set");

            var pAtmos = baseProf(); pAtmos.SetSpatial = true; pAtmos.SpatialFormat = AtmosHT;
            var pSonic = baseProf(); pSonic.SetSpatial = true; pSonic.SpatialFormat = Sonic;
            var stAtmos = St(0x63F, 0x63F, 0x63F, AtmosHT);
            Check(Switcher.FullyMatches(pAtmos, live, audio, stAtmos), "FullyMatches: Atmos profile active");
            Check(!Switcher.FullyMatches(pSonic, live, audio, stAtmos), "FullyMatches: Sonic profile not active while Atmos is on");
            Check(!Switcher.FullyMatches(pAtmos, live, audio, null), "FullyMatches: override profile not active without cached state");
            Check(!Switcher.FullyMatches(pAtmos, live, new AudioDevice { Id = "{other}", Name = "Other", Active = true, IsDefault = true }, stAtmos),
                  "FullyMatches: override profile not active on a different default output");

            var noOverride = baseProf();
            Check(Switcher.FullyMatches(noOverride, live, audio, null), "FullyMatches: profile without overrides unchanged");
        }
    }
}




