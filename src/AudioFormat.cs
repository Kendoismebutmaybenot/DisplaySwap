// Per-profile Windows speaker layout ("audio channels"), full-range speakers and spatial audio.
// Reads/writes the endpoint's device format, PhysicalSpeakers/FullRangeSpeakers properties and the
// WinRT SpatialAudioDeviceConfiguration API. All decision logic is in the pure planner Plan(); the
// executor runs a plan against an injected IAudioBackend, verifies the readback and rolls back on failure.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Xml;
using Microsoft.Win32;
using WinAudio = Windows.Media.Audio;
using WinFoundation = Windows.Foundation;

namespace DisplaySwap
{
    public class SpatialMode
    {
        public string Guid;   // "{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}"
        public string Name;   // "Dolby Atmos for Home Theater"
    }

    public class LayoutInfo
    {
        public uint Mask;
        public string Name;
        public string ShortName;
        public bool Hidden;   // known (so a saved value has a name) but not offered: Windows Speaker Setup doesn't list it
    }

    public class AudioFormatState
    {
        public string DeviceId;
        public bool Ok;
        public string Error;
        public byte[] FormatBlob;
        public uint FormatMask;
        public int Channels, Rate, Bits, ValidBits;
        public uint? PhysicalSpeakers;
        public uint? FullRange;
        public bool SpatialSupported;
        public string ActiveSpatial;   // normalized "{...}", OffGuid when spatial audio is off

        public AudioFormatState Clone()
        {
            var c = (AudioFormatState)MemberwiseClone();
            c.FormatBlob = FormatBlob == null ? null : (byte[])FormatBlob.Clone();
            return c;
        }
    }

    public class AudioCaps
    {
        public readonly List<uint> SupportedLayouts = new List<uint>();
        public string LayoutCheckError;   // set when Windows could not be asked; SupportedLayouts is then empty, not "none"
        public bool FromMemory;           // the output is off: these are what it supported the last time it was on
        public readonly List<SpatialMode> AvailableSpatial = new List<SpatialMode>();   // Off first
        public bool SpatialSupported;
        public bool Demo;
    }

    public class SpatialWriteResult
    {
        public bool Succeeded;
        public string Status;
    }

    public interface IAudioBackend
    {
        AudioFormatState Read(string deviceId);
        AudioCaps Caps(string deviceId);
        SpatialWriteResult WriteSpatial(string deviceId, string subtype);
        int WriteFormat(string deviceId, uint mask, AudioFormatState current);
        int WriteFormatBlob(string deviceId, byte[] blob);
        int WriteMasks(string deviceId, uint? physicalSpeakers, uint? fullRangeSpeakers);
        void Wait(int ms);
        DateTime Now { get; }
    }

    public class AudioStep
    {
        public string Kind;          // "spatial", "format", "masks", "restoreLayout"
        public string Spatial;       // spatial target GUID
        public uint Mask;            // format / restore layout mask
        public uint? Physical;       // masks step
        public uint? FullRange;      // masks step
        public bool IfChanged;       // format step: re-read first and only write when the format differs
    }

    public class AudioPlan
    {
        public char Rule;            // A, B, C, D, E, F (spatial + full-range without channels)
        public readonly List<AudioStep> Steps = new List<AudioStep>();
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Conflicts = new List<string>();
        public readonly List<string> Logs = new List<string>();

        // Expectations used by the executor (also useful in tests).
        public bool EffectiveChannels;
        public bool EffectiveSpatial;
        public bool EffectiveFullRange;
        public uint LayoutMask;
        public string SpatialGuid;
        public uint FullRangeTarget;       // group bits that must be set (normalized)
        public uint FullRangeGroupMask;    // bits Windows exposes as full-range for this layout (L & 0x633)
        public bool KeepFullShared;
        public uint SharedMask;
        public uint OldFullBits;
        public bool PreservePhysical;
        public bool PreserveFull;
        public bool PreserveSpatial;
        public string PreSpatial;
        public bool RestoreLayoutAfterOff;
        public uint RestoreLayoutMask;
        public bool SpatialModeOn;
        public string SpatialModeName;
    }

    public class AudioApplyResult
    {
        public bool AnythingRequested;
        public bool Ok;
        public bool RolledBack;
        public bool RollbackFailed;
        public string Conflict;
        public readonly List<string> Problems = new List<string>();
        public readonly List<string> Logs = new List<string>();
        public AudioPlan Plan;
        public AudioFormatState Before, After;
    }

    public static class AudioFormat
    {
        public const string OffGuid = "{00000000-0000-0000-0000-000000000000}";

        static readonly Guid SpeakerFmt = new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e");
        static readonly Guid EngineFmt = new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c");
        static readonly Guid PcmSubFormat = new Guid("00000001-0000-0010-8000-00aa00389b71");
        static readonly Guid KsDataTypeAudio = new Guid("73647561-0000-0010-8000-00aa00389b71");
        static readonly Guid KsSpecifierWaveFormatEx = new Guid("05589f81-c356-11ce-bf01-00aa0055595a");
        static readonly Guid IidDeviceTopology = new Guid("2A07407E-6497-4A18-9787-32F79BD0D98F");
        static readonly Guid IidKsFormatSupport = new Guid("3CB4A69D-BB6F-4D2B-95B7-452D2C155DB5");
        static readonly Audio.PropKey PhysicalKey = new Audio.PropKey { fmtid = SpeakerFmt, pid = 3 };
        static readonly Audio.PropKey FullRangeKey = new Audio.PropKey { fmtid = SpeakerFmt, pid = 6 };
        static readonly Audio.PropKey DeviceFormatKey = new Audio.PropKey { fmtid = EngineFmt, pid = 0 };

        // mmsys.cpl candidate layouts, in the order Speaker Setup tests them.
        public static readonly LayoutInfo[] Layouts = {
            new LayoutInfo { Mask = 0x63F, Name = "7.1 Surround", ShortName = "7.1" },
            new LayoutInfo { Mask = 0xFF,  Name = "7.1 (front-centre speakers)", ShortName = "7.1", Hidden = true },   // KSAUDIO_SPEAKER_7POINT1, dropped from Speaker Setup after XP
            new LayoutInfo { Mask = 0x60F, Name = "5.1 Surround (side speakers)", ShortName = "5.1" },
            new LayoutInfo { Mask = 0x3F,  Name = "5.1 (back speakers)", ShortName = "5.1" },
            new LayoutInfo { Mask = 0x33,  Name = "Quadraphonic", ShortName = "Quadraphonic" },
            new LayoutInfo { Mask = 0x107, Name = "Surround (4.0)", ShortName = "4.0" },
            new LayoutInfo { Mask = 0xF,   Name = "3.1 Surround", ShortName = "3.1" },
            new LayoutInfo { Mask = 0x3,   Name = "Stereo (2.0)", ShortName = "Stereo (2.0)" },
        };

        static readonly string GuidSonic = NormGuid(WinAudio.SpatialAudioFormatSubtype.WindowsSonic);
        static readonly string GuidAtmosHeadphones = NormGuid(WinAudio.SpatialAudioFormatSubtype.DolbyAtmosForHeadphones);
        static readonly string GuidAtmosHomeTheater = NormGuid(WinAudio.SpatialAudioFormatSubtype.DolbyAtmosForHomeTheater);
        static readonly string GuidAtmosSpeakers = NormGuid(WinAudio.SpatialAudioFormatSubtype.DolbyAtmosForSpeakers);
        static readonly string GuidDtsHeadphoneX = NormGuid(WinAudio.SpatialAudioFormatSubtype.DTSHeadphoneX);
        static readonly string GuidDtsXUltra = NormGuid(WinAudio.SpatialAudioFormatSubtype.DTSXUltra);
        static readonly string GuidDtsXHomeTheater = NormGuid(WinAudio.SpatialAudioFormatSubtype.DTSXForHomeTheater);

        static readonly SpatialMode[] KnownSpatial = {
            new SpatialMode { Guid = GuidSonic,            Name = "Windows Sonic for Headphones" },
            new SpatialMode { Guid = GuidAtmosHeadphones,  Name = "Dolby Atmos for Headphones" },
            new SpatialMode { Guid = GuidAtmosHomeTheater, Name = "Dolby Atmos for Home Theater" },
            new SpatialMode { Guid = GuidAtmosSpeakers,    Name = "Dolby Atmos for built-in speakers" },
            new SpatialMode { Guid = GuidDtsHeadphoneX,    Name = "DTS Headphone:X" },
            new SpatialMode { Guid = GuidDtsXUltra,        Name = "DTS:X Ultra" },
            new SpatialMode { Guid = GuidDtsXHomeTheater,  Name = "DTS:X for home theater" },
        };

        static string NormGuid(string g)
        {
            if (string.IsNullOrEmpty(g)) return null;
            Guid v;
            if (!Guid.TryParse(g.Trim(), out v)) return null;
            return "{" + v.ToString().ToUpperInvariant() + "}";
        }

        public static string NormalizeGuid(string g) { return NormGuid(g); }

        public static string EffectiveSpatial(Profile p)
        {
            return NormGuid(p == null ? null : p.SpatialFormat) ?? OffGuid;
        }

        /// <summary>Full-range settings only apply together with "Set audio channels"; ignored otherwise.</summary>
        public static bool EffectiveFullRange(Profile p)
        {
            return p != null && p.SetChannels && p.SetFullRange;
        }

        public static bool HasOverrides(Profile p)
        {
            return p != null && (p.SetChannels || EffectiveFullRange(p) || p.SetSpatial);
        }

        // Full-range dropdown options: 0 Keep Windows setting, 1 None, 2 Front only, 3 Front and surround.
        public const int FullRangeKeep = 0;
        public const int FullRangeNone = 1;
        public const int FullRangeFrontOnly = 2;
        public const int FullRangeFrontAndSurround = 3;

        /// <summary>Whether the layout exposes surround bits the "Front and surround" option can include.</summary>
        public static bool HasSurroundFullRange(uint layout)
        {
            return (layout & 0x630u) != 0;
        }

        /// <summary>Which dropdown option a saved profile shows for a layout.</summary>
        public static int FullRangeOption(Profile p, uint layout)
        {
            if (p == null || !p.SetFullRange) return FullRangeKeep;
            uint n = NormalizeFullRange(p.FullRangeMask, layout);
            if (n == 0) return FullRangeNone;
            if ((n & 0x3u) == 0x3u && (n & 0x630u) != 0) return FullRangeFrontAndSurround;
            return FullRangeFrontOnly;
        }

        /// <summary>Store the chosen dropdown option on the profile. Keep leaves FullRangeMask as saved.</summary>
        public static void SetFullRangeOption(Profile p, int option)
        {
            if (p == null) return;
            switch (option)
            {
                case FullRangeNone:
                    p.SetFullRange = true;
                    p.FullRangeMask = 0;
                    break;
                case FullRangeFrontOnly:
                    p.SetFullRange = true;
                    p.FullRangeMask = 0x3u;
                    break;
                case FullRangeFrontAndSurround:
                    p.SetFullRange = true;
                    p.FullRangeMask = 0x633u;
                    break;
                default:
                    p.SetFullRange = false;
                    break;
            }
        }

        /// <summary>Fill a "previous setup" snapshot profile's audio format fields from the live state.
        /// Full-range is only captured together with the channel layout.</summary>
        public static void ApplySnapshotAudio(Profile p, AudioFormatState st)
        {
            if (p == null || st == null || !st.Ok) return;
            string sp = NormGuid(st.ActiveSpatial) ?? OffGuid;
            p.SetSpatial = true;
            p.SpatialFormat = sp;
            if (sp == OffGuid)
            {
                p.SetChannels = true;
                p.ChannelMask = st.FormatMask;
                if (st.FullRange.HasValue)
                {
                    p.SetFullRange = true;
                    p.FullRangeMask = st.FullRange.Value;
                }
                return;
            }
            // A mode owns the output format. When Speaker Setup's layout is the one the mode uses
            // (7.1 for Atmos for Home Theater, stereo for Sonic), save it too: restoring then puts the
            // layout back before turning the mode on (rule B), instead of leaving whatever was set meanwhile.
            uint imposed = ImposedMask(sp);
            if (imposed != 0 && st.PhysicalSpeakers.HasValue && st.PhysicalSpeakers.Value == imposed)
            {
                p.SetChannels = true;
                p.ChannelMask = imposed;
                if (st.FullRange.HasValue)
                {
                    p.SetFullRange = true;
                    p.FullRangeMask = st.FullRange.Value;
                }
            }
        }

        public static LayoutInfo FindLayout(uint mask)
        {
            return Layouts.FirstOrDefault(l => l.Mask == mask);
        }

        public static string LayoutName(uint mask)
        {
            var l = FindLayout(mask);
            return l != null ? l.Name : "0x" + mask.ToString("X");
        }

        public static string LayoutShortName(uint mask)
        {
            var l = FindLayout(mask);
            return l != null ? l.ShortName : "0x" + mask.ToString("X");
        }

        /// <summary>Speaker names present in a channel mask, in fixed KSAUDIO bit order.
        /// Unknown bits are ignored.</summary>
        public static List<string> SpeakerNames(uint mask)
        {
            var names = new List<string>();
            if ((mask & 0x1u) != 0) names.Add("front left");
            if ((mask & 0x2u) != 0) names.Add("front right");
            if ((mask & 0x4u) != 0) names.Add("centre");
            if ((mask & 0x8u) != 0) names.Add("subwoofer");
            if ((mask & 0x10u) != 0) names.Add("back left");
            if ((mask & 0x20u) != 0) names.Add("back right");
            if ((mask & 0x40u) != 0) names.Add("front left-of-centre");
            if ((mask & 0x80u) != 0) names.Add("front right-of-centre");
            if ((mask & 0x100u) != 0) names.Add("back centre");
            if ((mask & 0x200u) != 0) names.Add("side left");
            if ((mask & 0x400u) != 0) names.Add("side right");
            return names;
        }

        public static string SpatialName(string guid)
        {
            var g = NormGuid(guid) ?? OffGuid;
            if (g == OffGuid) return "Off";
            var m = KnownSpatial.FirstOrDefault(x => x.Guid == g);
            return m != null ? m.Name : g;
        }

        /// <summary>Format mask Windows imposes for a spatial mode (verified on hardware). 0 = unknown.</summary>
        public static uint ImposedMask(string spatialGuid)
        {
            var g = NormGuid(spatialGuid) ?? OffGuid;
            if (g == GuidSonic) return 0x3;
            if (g == GuidAtmosHomeTheater) return 0x63F;
            return 0;
        }

        /// <summary>Full-range bits that make sense for a layout and selected groups: front pair + surround bits,
        /// with surround only allowed when the front pair is included.</summary>
        public static uint NormalizeFullRange(uint raw, uint layout)
        {
            uint f = raw & layout & (0x3u | 0x630u);
            if ((f & 0x3u) != 0x3u) f &= ~0x630u;
            return f;
        }

        /// <summary>Speaker groups Windows exposes as full-range for a layout: front pair + surround bits in the layout.
        /// Centre (0x4) and LFE (0x8) are never full-range and must never be touched.</summary>
        public static uint GroupMask(uint layout)
        {
            return layout & 0x633u;
        }

        public static bool FullRangeMatches(uint? actual, uint groupMask, uint target)
        {
            return actual.HasValue && (actual.Value & groupMask) == target;
        }

        public static uint PopCount(uint mask)
        {
            uint n = 0;
            for (uint x = mask; x != 0; x >>= 1) if ((x & 1) != 0) n++;
            return n;
        }

        public static AudioPlan Plan(Profile p, AudioFormatState current, AudioCaps caps)
        {
            var plan = new AudioPlan();
            if (p == null || !HasOverrides(p)) return plan;
            if (current == null || !current.Ok)
            {
                plan.Warnings.Add("Audio settings skipped: could not read the audio output state.");
                return plan;
            }
            bool wantCh = p.SetChannels;
            bool wantFr = EffectiveFullRange(p);
            bool wantSp = p.SetSpatial;
            uint L = p.ChannelMask;
            string S = EffectiveSpatial(p);
            uint curFmt = current.FormatMask;
            uint? curPhys = current.PhysicalSpeakers;
            uint? curFull = current.FullRange;
            string curSpatial = NormGuid(current.ActiveSpatial) ?? OffGuid;

            bool supportedLayout = caps != null && caps.SupportedLayouts.Contains(L);
            bool ch = wantCh && supportedLayout;
            if (wantCh && !supportedLayout)
                plan.Warnings.Add(caps != null && !string.IsNullOrEmpty(caps.LayoutCheckError)
                    ? "Audio channels not changed: could not check which layouts this output supports (" + caps.LayoutCheckError + ")."
                    : "Audio channels not changed: " + LayoutName(L) + " is not supported by this output.");

            bool sp = wantSp && (S == OffGuid || (caps != null && caps.AvailableSpatial.Any(m => NormGuid(m.Guid) == S)));
            if (wantSp && !sp)
                plan.Warnings.Add("Spatial audio not changed: " + SpatialName(S) + " is not available on this output.");

            bool fr = wantFr && (wantCh ? ch : true);
            uint F = 0;

            // Channels set, spatial left alone, but a spatial mode is on that Windows can't keep with this layout:
            // the profile still switches. Spatial audio goes Off first (the verified order), exactly like Rule A.
            string forcedOffFrom = null;
            if (ch && !wantSp && curSpatial != OffGuid)
            {
                bool inEffect = curFmt == L && curPhys.HasValue && curPhys.Value == L;
                uint imp = ImposedMask(curSpatial);
                bool sameFormat = imp != 0 && imp == L && curFmt == L;
                if (!inEffect && !sameFormat) { forcedOffFrom = curSpatial; sp = true; S = OffGuid; }
            }

            if (ch && sp)
            {
                if (S == OffGuid)
                {
                    // Rule A: spatial Off first, then layout, then full-range.
                    plan.Rule = 'A';
                    if (forcedOffFrom != null)
                        plan.Logs.Add(SpatialName(forcedOffFrom) + " turned off: Windows can't keep it on with " + LayoutName(L) + ".");
                    plan.EffectiveChannels = true;
                    plan.EffectiveSpatial = true;
                    plan.LayoutMask = L;
                    plan.SpatialGuid = OffGuid;
                    if (wantFr) { plan.EffectiveFullRange = true; plan.FullRangeGroupMask = GroupMask(L); F = NormalizeFullRange(p.FullRangeMask, L); plan.FullRangeTarget = F; }
                    if (curSpatial != OffGuid) plan.Steps.Add(new AudioStep { Kind = "spatial", Spatial = OffGuid });
                    // Turning a mode off can drop the output back to Windows' default format (2ch 48 kHz on HDMI),
                    // so after it the layout is checked again even when the mode had it set already.
                    bool needFormat = curFmt != L || curSpatial != OffGuid;
                    if (needFormat) plan.Steps.Add(new AudioStep { Kind = "format", Mask = L, IfChanged = curFmt == L });
                    bool physDiff = !(curPhys.HasValue && curPhys.Value == L);
                    bool fullDiff = wantFr && !FullRangeMatches(curFull, plan.FullRangeGroupMask, F);
                    if (needFormat || physDiff || fullDiff)
                    {
                        if (needFormat && !wantFr)
                        {
                            plan.KeepFullShared = true;
                            plan.SharedMask = curFmt & L;
                            plan.OldFullBits = curFull ?? 0;
                        }
                        if (physDiff || fullDiff || needFormat)
                            plan.Steps.Add(new AudioStep { Kind = "masks", Physical = L, FullRange = wantFr ? (uint?)F : null });
                    }
                    else if (needFormat && !wantFr)
                    {
                        plan.KeepFullShared = true;
                        plan.SharedMask = curFmt & L;
                        plan.OldFullBits = curFull ?? 0;
                    }
                }
                else
                {
                    // Rule B: both enabled, spatial is a mode. Preflight conflict check first.
                    plan.Rule = 'B';
                    uint imposed = ImposedMask(S);
                    if (imposed != 0 && imposed != L)
                    {
                        plan.Conflicts.Add(ConflictMessage(L, S, imposed));
                        return plan;
                    }
                    plan.EffectiveChannels = true;
                    plan.EffectiveSpatial = true;
                    plan.LayoutMask = L;
                    plan.SpatialGuid = S;
                    plan.SpatialModeOn = true;
                    plan.SpatialModeName = SpatialName(S);
                    if (wantFr) { plan.EffectiveFullRange = true; plan.FullRangeGroupMask = GroupMask(L); F = NormalizeFullRange(p.FullRangeMask, L); plan.FullRangeTarget = F; }
                    bool needFormat = curFmt != L;
                    if (needFormat)
                    {
                        plan.Steps.Add(new AudioStep { Kind = "format", Mask = L });
                        if (!wantFr)
                        {
                            plan.KeepFullShared = true;
                            plan.SharedMask = curFmt & L;
                            plan.OldFullBits = curFull ?? 0;
                        }
                    }
                    bool physDiff = !(curPhys.HasValue && curPhys.Value == L);
                    bool fullDiff = wantFr && !FullRangeMatches(curFull, plan.FullRangeGroupMask, F);
                    if (needFormat || physDiff || fullDiff)
                        plan.Steps.Add(new AudioStep { Kind = "masks", Physical = L, FullRange = wantFr ? (uint?)F : null });
                    if (curSpatial != S || needFormat)
                        plan.Steps.Add(new AudioStep { Kind = "spatial", Spatial = S });
                }
            }
            else if (ch && !sp)
            {
                // Rule C: channels only; spatial audio must be preserved.
                plan.Rule = 'C';
                uint imposed = ImposedMask(curSpatial);
                bool layoutInEffect = curFmt == L && curPhys.HasValue && curPhys.Value == L;
                bool curOff = curSpatial == OffGuid;
                if (layoutInEffect)
                {
                    plan.EffectiveChannels = true;
                    plan.PreserveSpatial = true;
                    plan.PreSpatial = curSpatial;
                    plan.LayoutMask = L;
                    if (wantFr)
                    {
                        plan.EffectiveFullRange = true; plan.FullRangeGroupMask = GroupMask(L); F = NormalizeFullRange(p.FullRangeMask, L); plan.FullRangeTarget = F;
                        bool fullDiff = !FullRangeMatches(curFull, plan.FullRangeGroupMask, F);
                        if (fullDiff) plan.Steps.Add(new AudioStep { Kind = "masks", FullRange = F });
                    }
                }
                else if (curOff)
                {
                    plan.EffectiveChannels = true;
                    plan.PreserveSpatial = true;
                    plan.PreSpatial = curSpatial;
                    plan.LayoutMask = L;
                    if (wantFr) { plan.EffectiveFullRange = true; plan.FullRangeGroupMask = GroupMask(L); F = NormalizeFullRange(p.FullRangeMask, L); plan.FullRangeTarget = F; }
                    bool needFormat = curFmt != L;
                    if (needFormat)
                    {
                        plan.Steps.Add(new AudioStep { Kind = "format", Mask = L });
                        if (!wantFr)
                        {
                            plan.KeepFullShared = true;
                            plan.SharedMask = curFmt & L;
                            plan.OldFullBits = curFull ?? 0;
                        }
                    }
                    bool physDiff = !(curPhys.HasValue && curPhys.Value == L);
                    bool fullDiff = wantFr && !FullRangeMatches(curFull, plan.FullRangeGroupMask, F);
                    if (needFormat || physDiff || fullDiff)
                        plan.Steps.Add(new AudioStep { Kind = "masks", Physical = L, FullRange = wantFr ? (uint?)F : null });
                }
                else if (imposed != 0 && imposed == L && curFmt == L)
                {
                    // A mode owns the same channel format; only speaker properties differ: SetPropertyValue only.
                    plan.EffectiveChannels = true;
                    plan.PreserveSpatial = true;
                    plan.PreSpatial = curSpatial;
                    plan.LayoutMask = L;
                    if (wantFr) { plan.EffectiveFullRange = true; plan.FullRangeGroupMask = GroupMask(L); F = NormalizeFullRange(p.FullRangeMask, L); plan.FullRangeTarget = F; }
                    bool physDiff = !(curPhys.HasValue && curPhys.Value == L);
                    bool fullDiff = wantFr && !FullRangeMatches(curFull, plan.FullRangeGroupMask, F);
                    if (physDiff || fullDiff)
                        plan.Steps.Add(new AudioStep { Kind = "masks", Physical = physDiff ? L : (uint?)null, FullRange = wantFr ? (uint?)F : null });
                }
                else
                {
                    string warn = "Audio channels not changed: " + SpatialName(curSpatial) + " is on and controls the channel format. Turn on 'Set spatial audio' and choose Off";
                    if (imposed != 0) warn += ", or choose " + LayoutShortName(imposed);
                    warn += ".";
                    plan.Warnings.Add(warn);
                    plan.EffectiveChannels = false;
                    plan.EffectiveFullRange = false;
                }
            }
            else if (!ch && sp)
            {
                // Rule D (spatial only) or F (spatial + full-range without channels).
                plan.Rule = fr ? 'F' : 'D';
                plan.EffectiveSpatial = true;
                plan.SpatialGuid = S;
                plan.PreservePhysical = true;
                plan.PreSpatial = curSpatial;
                if (S != OffGuid) { plan.SpatialModeOn = true; plan.SpatialModeName = SpatialName(S); }

                bool restoreEligible = false;
                if (S == OffGuid && curSpatial != OffGuid)
                {
                    if (curPhys.HasValue && caps != null && caps.SupportedLayouts.Contains(curPhys.Value))
                    {
                        restoreEligible = true;
                        plan.RestoreLayoutAfterOff = true;
                        plan.RestoreLayoutMask = curPhys.Value;
                    }
                    else
                    {
                        plan.Warnings.Add("Audio channels not restored after turning spatial audio off: " +
                            (curPhys.HasValue ? LayoutName(curPhys.Value) + " is not a supported speaker layout" : "the speaker layout is unknown") + ".");
                    }
                }

                uint layoutForFr = curFmt;
                if (S == OffGuid && curSpatial != OffGuid && restoreEligible) layoutForFr = curPhys.Value;
                else if (S != OffGuid && ImposedMask(S) != 0) layoutForFr = ImposedMask(S);

                if (fr)
                {
                    plan.EffectiveFullRange = true;
                    plan.FullRangeGroupMask = GroupMask(layoutForFr);
                    F = NormalizeFullRange(p.FullRangeMask, layoutForFr);
                    plan.FullRangeTarget = F;
                }
                else
                {
                    plan.PreserveFull = true;
                }

                if (curSpatial != S)
                {
                    plan.Steps.Add(new AudioStep { Kind = "spatial", Spatial = S });
                    if (plan.RestoreLayoutAfterOff)
                        plan.Steps.Add(new AudioStep { Kind = "restoreLayout", Mask = plan.RestoreLayoutMask });
                }
                if (fr)
                {
                    bool fullDiff = !FullRangeMatches(curFull, plan.FullRangeGroupMask, F);
                    if (fullDiff || plan.RestoreLayoutAfterOff || (S != OffGuid && layoutForFr != curFmt))
                        plan.Steps.Add(new AudioStep { Kind = "masks", FullRange = F });
                }
            }
            else if (!ch && !sp && fr)
            {
                // Rule E: full-range only, applies to the current layout via SetPropertyValue only.
                plan.Rule = 'E';
                plan.LayoutMask = curFmt;
                plan.EffectiveFullRange = true;
                plan.FullRangeGroupMask = GroupMask(curFmt);
                F = NormalizeFullRange(p.FullRangeMask, curFmt);
                plan.FullRangeTarget = F;
                plan.PreservePhysical = true;
                plan.PreserveSpatial = true;
                plan.PreSpatial = curSpatial;
                bool fullDiff = !FullRangeMatches(curFull, plan.FullRangeGroupMask, F);
                if (fullDiff) plan.Steps.Add(new AudioStep { Kind = "masks", FullRange = F });
            }
            return plan;
        }

        public static string ConflictMessage(uint layout, string spatialGuid, uint imposed)
        {
            string lname = LayoutName(layout);
            string mname = SpatialName(spatialGuid);
            string imp = imposed == 0x63F ? "7.1" : imposed == 0x3 ? "Stereo (2.0)" : LayoutShortName(imposed);
            return lname + " can't stay set while " + mname + " is on: Windows switches the output to " + imp +
                   ". Pick " + imp + " or turn spatial audio off.";
        }

        public static string SkipReason(Profile p, AudioDevice dev, bool isDefault)
        {
            if (!HasOverrides(p)) return null;
            if (string.IsNullOrEmpty(p.AudioName))
                return "Audio channels/spatial skipped: sound output is 'Don't change'.";
            if (dev == null || !dev.Active || !isDefault)
                return "Audio channels/spatial skipped: sound output '" + p.AudioName + "' not available";
            return null;
        }

        public static AudioApplyResult Apply(Profile p, IAudioBackend backend, string deviceId, Action<string> log)
        {
            var res = new AudioApplyResult { AnythingRequested = HasOverrides(p) };
            Action<string> L = m => { res.Logs.Add(m); if (log != null) log(m); };
            if (!res.AnythingRequested) return res;
            if (backend == null) { res.Problems.Add("Audio settings skipped: no audio backend."); return res; }
            if (string.IsNullOrEmpty(deviceId)) { res.Problems.Add("Audio settings skipped: no sound output."); return res; }

            AudioFormatState pre = backend.Read(deviceId);
            if (pre == null || !pre.Ok)
            {
                string msg = "Audio settings skipped: could not read the audio output state" +
                             (pre != null && !string.IsNullOrEmpty(pre.Error) ? " (" + pre.Error + ")" : "") + ".";
                res.Problems.Add(msg); L(msg); return res;
            }
            res.Before = pre;
            AudioCaps caps = backend.Caps(deviceId);
            AudioPlan plan = Plan(p, pre, caps);
            res.Plan = plan;
            foreach (var lg in plan.Logs) L(lg);
            foreach (var w in plan.Warnings) { res.Problems.Add(w); L(w); }
            foreach (var c in plan.Conflicts) { res.Problems.Add(c); L(c); }
            if (plan.Conflicts.Count > 0)
            {
                res.Conflict = string.Join(" ", plan.Conflicts);
                res.After = pre;
                res.Ok = false;
                return res;
            }
            if (plan.Steps.Count == 0)
            {
                if (plan.Warnings.Count == 0) L("Audio settings already match.");
                res.After = pre;
                res.Ok = res.Problems.Count == 0;
                return res;
            }

            bool wrote = false, spatialWriteFailed = false, restoreLayoutFailed = false;
            string spatialFailStatus = null;
            var cur = pre;
            foreach (var step in plan.Steps)
            {
                if (step.Kind == "spatial")
                {
                    L("Spatial audio -> " + SpatialName(step.Spatial));
                    wrote = true;
                    var wr = backend.WriteSpatial(deviceId, step.Spatial);
                    if (wr == null || !wr.Succeeded)
                    {
                        spatialWriteFailed = true;
                        spatialFailStatus = wr == null ? "UnknownError" : (wr.Status ?? "UnknownError");
                        string w = "Spatial audio could not be changed to " + SpatialName(step.Spatial) + ": Windows reported " + spatialFailStatus + ".";
                        res.Problems.Add(w); L(w);
                    }
                }
                else if (step.Kind == "format")
                {
                    if (step.IfChanged)
                    {
                        backend.Wait(300);   // let the previous change land before reading
                        cur = backend.Read(deviceId) ?? cur;
                        if (cur.FormatMask == step.Mask) continue;
                    }
                    L("Audio channels -> " + LayoutName(step.Mask));
                    wrote = true;
                    int hr = backend.WriteFormat(deviceId, step.Mask, cur);
                    if (hr != 0)
                    {
                        string w = "Changing the audio channel format to " + LayoutName(step.Mask) + " failed (0x" + hr.ToString("X8") + ").";
                        res.Problems.Add(w); L(w);
                    }
                }
                else if (step.Kind == "masks")
                {
                    cur = backend.Read(deviceId) ?? cur;
                    uint? phys = step.Physical, full = step.FullRange;
                    if (phys.HasValue && cur.PhysicalSpeakers.HasValue && cur.PhysicalSpeakers.Value == phys.Value) phys = null;
                    if (full.HasValue)
                    {
                        // Only touch the groups Windows exposes for this layout; keep centre/LFE and any other bits as they are.
                        uint g = plan.FullRangeGroupMask;
                        uint desired = ((cur.FullRange ?? 0u) & ~g) | (full.Value & g);
                        full = (cur.FullRange.HasValue && cur.FullRange.Value == desired) ? (uint?)null : desired;
                    }
                    if (phys.HasValue || full.HasValue)
                    {
                        string what = (phys.HasValue ? "speakers 0x" + phys.Value.ToString("X") : "") +
                                      (phys.HasValue && full.HasValue ? ", " : "") +
                                      (full.HasValue ? "full-range 0x" + full.Value.ToString("X") : "");
                        L("Speaker settings -> " + what);
                        wrote = true;
                        int hr = backend.WriteMasks(deviceId, phys, full);
                        if (hr != 0)
                        {
                            string w = "Changing the speaker settings failed (0x" + hr.ToString("X8") + ").";
                            res.Problems.Add(w); L(w);
                        }
                    }
                }
                else if (step.Kind == "restoreLayout")
                {
                    cur = backend.Read(deviceId) ?? cur;
                    if (cur.FormatMask != step.Mask)
                    {
                        L("Restoring speaker layout -> " + LayoutName(step.Mask));
                        wrote = true;
                        int hr = backend.WriteFormat(deviceId, step.Mask, cur);
                        if (hr != 0)
                        {
                            restoreLayoutFailed = true;
                            string w = "Speaker layout was not restored after turning spatial audio off (0x" + hr.ToString("X8") + ").";
                            res.Problems.Add(w); L(w);
                        }
                    }
                }
            }

            // Settle, then read back.
            backend.Wait(500);
            var final = backend.Read(deviceId) ?? pre;

            // Corrective actions described in the rules (Keep full-range shared bits, preserve masks in D/E/F).
            bool corrected = false;
            if (plan.KeepFullShared && plan.SharedMask != 0)
            {
                uint oldFull = plan.OldFullBits;
                uint newFull = final.FullRange ?? 0;
                uint shared = plan.SharedMask;
                if ((newFull & shared) != (oldFull & shared))
                {
                    uint desired = (newFull & ~shared) | (oldFull & shared);
                    L("Full-range speakers: keeping Windows' existing setting for speakers that stay (0x" + desired.ToString("X") + ").");
                    wrote = true;
                    backend.WriteMasks(deviceId, null, desired);
                    corrected = true;
                }
            }
            if (plan.PreservePhysical && pre.PhysicalSpeakers.HasValue && (!final.PhysicalSpeakers.HasValue || final.PhysicalSpeakers.Value != pre.PhysicalSpeakers.Value))
            {
                L("Restoring PhysicalSpeakers 0x" + pre.PhysicalSpeakers.Value.ToString("X") + ".");
                wrote = true;
                backend.WriteMasks(deviceId, pre.PhysicalSpeakers, null);
                corrected = true;
            }
            if (plan.PreserveFull && pre.FullRange.HasValue && (!final.FullRange.HasValue || final.FullRange.Value != pre.FullRange.Value))
            {
                L("Restoring FullRangeSpeakers 0x" + pre.FullRange.Value.ToString("X") + ".");
                wrote = true;
                backend.WriteMasks(deviceId, null, pre.FullRange);
                corrected = true;
            }
            if (corrected)
            {
                backend.Wait(500);
                final = backend.Read(deviceId) ?? final;
            }

            // Retry the read for up to 3 s before declaring a mismatch.
            var deadline = backend.Now.AddMilliseconds(3000);
            while (!HardExpected(plan, final, pre) && backend.Now < deadline)
            {
                backend.Wait(250);
                final = backend.Read(deviceId) ?? final;
            }

            if (HardExpected(plan, final, pre))
            {
                // Warn-only checks (where the rules say "warn" instead of rolling back).
                if (plan.KeepFullShared && plan.SharedMask != 0 && plan.Rule != 'B')
                {
                    uint newFull = final.FullRange ?? 0;
                    if ((newFull & plan.SharedMask) != (plan.OldFullBits & plan.SharedMask))
                    {
                        string w = "Full-range speakers could not be kept for speakers that stay (Windows reports 0x" + newFull.ToString("X") + ").";
                        res.Problems.Add(w); L(w);
                    }
                }
                if (plan.PreservePhysical && pre.PhysicalSpeakers.HasValue && (!final.PhysicalSpeakers.HasValue || final.PhysicalSpeakers.Value != pre.PhysicalSpeakers.Value))
                {
                    string w = "PhysicalSpeakers could not be restored (Windows reports " + HexOpt(final.PhysicalSpeakers) + ").";
                    res.Problems.Add(w); L(w);
                }
                if (plan.PreserveFull && pre.FullRange.HasValue && (!final.FullRange.HasValue || final.FullRange.Value != pre.FullRange.Value))
                {
                    string w = "Full-range speaker setting could not be restored (Windows reports " + HexOpt(final.FullRange) + ").";
                    res.Problems.Add(w); L(w);
                }
                if (plan.RestoreLayoutAfterOff && final.FormatMask != plan.RestoreLayoutMask)
                {
                    if (!restoreLayoutFailed)
                    {
                        string w = "Speaker layout was not restored after turning spatial audio off (Windows reports " + LayoutName(final.FormatMask) + ").";
                        res.Problems.Add(w); L(w);
                    }
                }
                if (plan.SpatialModeOn && plan.EffectiveSpatial)
                    L("Windows outputs " + final.Channels + " channels while " + plan.SpatialModeName + " is on.");
                res.After = final;
                res.Ok = res.Problems.Count == 0;
                if (res.Ok) L("Audio settings applied.");
                return res;
            }

            // Mismatch: roll back when anything was written, then report what Windows actually did.
            bool stateChanged = !StatesEqual(final, pre);
            if (plan.Rule == 'B')
            {
                string conflict = "Audio settings conflict: Windows reports " + DescribeState(final) +
                                  " instead of " + DescribeExpected(plan) + ".";
                res.Conflict = conflict;
                res.Problems.Add(conflict); L(conflict);
                if (wrote) DoRollback(backend, deviceId, pre, res, L, final);
                res.After = res.RolledBack || res.RollbackFailed ? LastRead(backend, deviceId, final) : final;
                res.Ok = false;
                return res;
            }
            if (spatialWriteFailed && !stateChanged)
            {
                // Non-Succeeded spatial status already warned; nothing was changed, so nothing to roll back.
                res.After = final;
                res.Ok = false;
                return res;
            }
            string mismatch = "Audio settings did not change as requested: Windows reports " + DescribeState(final) +
                              " instead of " + DescribeExpected(plan) + ".";
            res.Problems.Add(mismatch); L(mismatch);
            if (wrote) DoRollback(backend, deviceId, pre, res, L, final);
            res.After = res.RolledBack || res.RollbackFailed ? LastRead(backend, deviceId, final) : final;
            res.Ok = false;
            return res;
        }

        static AudioFormatState LastRead(IAudioBackend backend, string deviceId, AudioFormatState fallback)
        {
            try { return backend.Read(deviceId) ?? fallback; } catch { return fallback; }
        }

        static bool HardExpected(AudioPlan plan, AudioFormatState s, AudioFormatState pre)
        {
            if (s == null) return false;
            if (plan.EffectiveSpatial)
            {
                if ((NormGuid(s.ActiveSpatial) ?? OffGuid) != plan.SpatialGuid) return false;
            }
            else if (plan.PreserveSpatial)
            {
                if ((NormGuid(s.ActiveSpatial) ?? OffGuid) != (NormGuid(plan.PreSpatial) ?? OffGuid)) return false;
            }
            if (plan.EffectiveChannels)
            {
                if (s.FormatMask != plan.LayoutMask) return false;
                if (!s.PhysicalSpeakers.HasValue || s.PhysicalSpeakers.Value != plan.LayoutMask) return false;
            }
            if (plan.EffectiveFullRange)
            {
                if (!FullRangeMatches(s.FullRange, plan.FullRangeGroupMask, plan.FullRangeTarget)) return false;
            }
            else if (plan.KeepFullShared && plan.SharedMask != 0 && plan.Rule == 'B')
            {
                if (((s.FullRange ?? 0) & plan.SharedMask) != (plan.OldFullBits & plan.SharedMask)) return false;
            }
            return true;
        }

        static void DoRollback(IAudioBackend backend, string deviceId, AudioFormatState pre, AudioApplyResult res, Action<string> log, AudioFormatState current)
        {
            log("Rolling back audio settings...");
            var cur = current ?? pre;
            // 1. format blob (if changed)
            if (!BlobEquals(cur.FormatBlob, pre.FormatBlob) && pre.FormatBlob != null)
            {
                backend.WriteFormatBlob(deviceId, pre.FormatBlob);
                backend.Wait(500);
                cur = backend.Read(deviceId) ?? cur;
            }
            // 2. PhysicalSpeakers
            if (pre.PhysicalSpeakers.HasValue && (!cur.PhysicalSpeakers.HasValue || cur.PhysicalSpeakers.Value != pre.PhysicalSpeakers.Value))
                backend.WriteMasks(deviceId, pre.PhysicalSpeakers, null);
            // 3. FullRangeSpeakers
            if (pre.FullRange.HasValue && (!cur.FullRange.HasValue || cur.FullRange.Value != pre.FullRange.Value))
                backend.WriteMasks(deviceId, null, pre.FullRange);
            // 4. spatial (pre GUID)
            cur = backend.Read(deviceId) ?? cur;
            string curSp = NormGuid(cur.ActiveSpatial) ?? OffGuid;
            string preSp = NormGuid(pre.ActiveSpatial) ?? OffGuid;
            if (curSp != preSp) backend.WriteSpatial(deviceId, preSp);

            // Read back.
            backend.Wait(500);
            var deadline = backend.Now.AddMilliseconds(3000);
            var s = backend.Read(deviceId) ?? cur;
            while (!StatesEqual(s, pre) && backend.Now < deadline)
            {
                backend.Wait(250);
                s = backend.Read(deviceId) ?? s;
            }
            if (StatesEqual(s, pre))
            {
                res.RolledBack = true;
                log("Audio settings restored to their previous state.");
            }
            else
            {
                res.RollbackFailed = true;
                string left = LeftDifferences(s, pre);
                string msg = "Rollback failed: " + left;
                res.Problems.Add(msg); log(msg);
            }
        }

        static string LeftDifferences(AudioFormatState now, AudioFormatState pre)
        {
            var diffs = new List<string>();
            if (!BlobEquals(now.FormatBlob, pre.FormatBlob) || now.FormatMask != pre.FormatMask)
                diffs.Add("channel format is " + FormatShort(now) + " (was " + FormatShort(pre) + ")");
            if (now.PhysicalSpeakers != pre.PhysicalSpeakers)
                diffs.Add("PhysicalSpeakers is " + HexOpt(now.PhysicalSpeakers) + " (was " + HexOpt(pre.PhysicalSpeakers) + ")");
            if (now.FullRange != pre.FullRange)
                diffs.Add("FullRangeSpeakers is " + HexOpt(now.FullRange) + " (was " + HexOpt(pre.FullRange) + ")");
            string ns = NormGuid(now.ActiveSpatial) ?? OffGuid, ps = NormGuid(pre.ActiveSpatial) ?? OffGuid;
            if (ns != ps)
                diffs.Add("spatial audio is " + SpatialName(ns) + " (was " + SpatialName(ps) + ")");
            return diffs.Count == 0 ? "state could not be verified" : string.Join("; ", diffs);
        }

        static string DescribeState(AudioFormatState s)
        {
            string sp = NormGuid(s.ActiveSpatial) ?? OffGuid;
            return "spatial " + SpatialName(sp) + ", format " + FormatShort(s) +
                   ", PhysicalSpeakers " + HexOpt(s.PhysicalSpeakers) + ", FullRangeSpeakers " + HexOpt(s.FullRange);
        }

        static string DescribeExpected(AudioPlan plan)
        {
            var parts = new List<string>();
            if (plan.EffectiveSpatial) parts.Add("spatial " + SpatialName(plan.SpatialGuid));
            if (plan.EffectiveChannels) parts.Add("layout " + LayoutName(plan.LayoutMask) + " (0x" + plan.LayoutMask.ToString("X") + ")");
            if (plan.EffectiveFullRange) parts.Add("full-range 0x" + plan.FullRangeTarget.ToString("X"));
            return parts.Count == 0 ? "the requested audio settings" : string.Join(", ", parts);
        }

        static string FormatShort(AudioFormatState s)
        {
            return s.Channels + "ch " + s.Rate + " Hz " + s.Bits + "-bit mask 0x" + s.FormatMask.ToString("X");
        }

        static string HexOpt(uint? v) { return v.HasValue ? "0x" + v.Value.ToString("X") : "missing"; }

        static bool StatesEqual(AudioFormatState a, AudioFormatState b)
        {
            if (a == null || b == null) return a == b;
            if (!BlobEquals(a.FormatBlob, b.FormatBlob)) return false;
            if (a.FormatMask != b.FormatMask) return false;
            if (a.PhysicalSpeakers != b.PhysicalSpeakers) return false;
            if (a.FullRange != b.FullRange) return false;
            if ((NormGuid(a.ActiveSpatial) ?? OffGuid) != (NormGuid(b.ActiveSpatial) ?? OffGuid)) return false;
            return true;
        }

        public static bool BlobEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // ---------------- demo mode ----------------
        public static AudioCaps DemoCaps()
        {
            var c = new AudioCaps { Demo = true, SpatialSupported = true };
            c.SupportedLayouts.AddRange(new uint[] { 0x3, 0x3F, 0x60F, 0x63F });
            c.AvailableSpatial.Add(new SpatialMode { Guid = OffGuid, Name = "Off" });
            c.AvailableSpatial.Add(new SpatialMode { Guid = GuidSonic, Name = "Windows Sonic for Headphones" });
            c.AvailableSpatial.Add(new SpatialMode { Guid = GuidAtmosHomeTheater, Name = "Dolby Atmos for Home Theater" });
            return c;
        }

        static AudioFormatState DemoState(string deviceId)
        {
            return new AudioFormatState {
                DeviceId = deviceId, Ok = true, Channels = 2, Rate = 48000, Bits = 16, ValidBits = 16,
                FormatMask = 0x3, FormatBlob = BuildWfx(2, 48000, 16, 16, 0x3),
                PhysicalSpeakers = 0x3, FullRange = 0x3, SpatialSupported = true, ActiveSpatial = OffGuid
            };
        }

        // ---------------- real COM backend ----------------
        public static AudioFormatState Read(string deviceId)
        {
            if (Demo.On) return DemoState(deviceId);
            return ReadReal(deviceId);
        }

        public static AudioCaps CapsFor(string deviceId)
        {
            if (Demo.On) return DemoCaps();
            var caps = new AudioCaps();
            string layoutError;
            caps.SupportedLayouts.AddRange(SupportedLayouts(deviceId, out layoutError));
            caps.LayoutCheckError = layoutError;
            caps.AvailableSpatial.AddRange(AvailableSpatial(deviceId));
            caps.SpatialSupported = caps.AvailableSpatial.Count > 1;
            return caps;
        }

        static AudioFormatState ReadReal(string deviceId)
        {
            var st = new AudioFormatState { DeviceId = deviceId, ActiveSpatial = OffGuid };
            var d = Audio.OpenDevice(deviceId);
            if (d == null) { st.Error = "device not found"; return st; }
            try
            {
                st.FormatBlob = ReadBlob(d, DeviceFormatKey);
                ParseFormat(st.FormatBlob, st);
                st.PhysicalSpeakers = ReadU4(d, PhysicalKey);
                st.FullRange = ReadU4(d, FullRangeKey);
                try
                {
                    var cfg = WinAudio.SpatialAudioDeviceConfiguration.GetForDeviceId(SwdId(deviceId));
                    if (cfg != null)
                    {
                        st.SpatialSupported = cfg.IsSpatialAudioSupported;
                        var active = cfg.ActiveSpatialAudioFormat;
                        st.ActiveSpatial = NormGuid(active) ?? OffGuid;
                    }
                }
                catch { st.SpatialSupported = false; st.ActiveSpatial = OffGuid; }
                st.Ok = true;
            }
            catch (Exception e) { st.Error = e.Message; st.Ok = false; }
            finally { Marshal.ReleaseComObject(d); }
            return st;
        }

        static uint? ReadU4(Audio.IMMDevice d, Audio.PropKey key)
        {
            Audio.IPropertyStore ps;
            if (d.OpenPropertyStore(0, out ps) != 0 || ps == null) return null;
            try
            {
                var k = key; Audio.PropVariant v;
                if (ps.GetValue(ref k, out v) != 0) return null;
                try { return v.vt == 19 /*VT_UI4*/ ? v.u4 : (uint?)null; }
                finally { Audio.PropVariantClear(ref v); }
            }
            finally { Marshal.ReleaseComObject(ps); }
        }

        static byte[] ReadBlob(Audio.IMMDevice d, Audio.PropKey key)
        {
            Audio.IPropertyStore ps;
            if (d.OpenPropertyStore(0, out ps) != 0 || ps == null) return null;
            try
            {
                var k = key; Audio.PropVariant v;
                if (ps.GetValue(ref k, out v) != 0) return null;
                try
                {
                    if (v.vt != 65 /*VT_BLOB*/ || v.blobData == IntPtr.Zero) return null;
                    var b = new byte[v.blobSize];
                    Marshal.Copy(v.blobData, b, 0, b.Length);
                    return b;
                }
                finally { Audio.PropVariantClear(ref v); }
            }
            finally { Marshal.ReleaseComObject(ps); }
        }

        static void ParseFormat(byte[] blob, AudioFormatState st)
        {
            st.FormatMask = 0; st.Channels = 0; st.Rate = 0; st.Bits = 0; st.ValidBits = 0;
            if (blob == null || blob.Length < 18) return;
            int tag = BitConverter.ToUInt16(blob, 0);
            st.Channels = BitConverter.ToUInt16(blob, 2);
            st.Rate = BitConverter.ToInt32(blob, 4);
            st.Bits = BitConverter.ToUInt16(blob, 14);
            st.ValidBits = st.Bits;
            if (tag == 0xFFFE && blob.Length >= 24)
            {
                if (blob.Length >= 20) st.ValidBits = BitConverter.ToUInt16(blob, 18);
                st.FormatMask = BitConverter.ToUInt32(blob, 20);
            }
            else if (tag == 1)
            {
                st.FormatMask = st.Channels == 1 ? 0x4u : st.Channels == 2 ? 0x3u : 0u;
            }
        }

        public static byte[] BuildWfx(uint mask, int rate, int bits, int validBits)
        {
            int ch = (int)PopCount(mask);
            return BuildWfx(ch, rate, bits, validBits, mask);
        }

        static byte[] BuildWfx(int ch, int rate, int bits, int validBits, uint mask)
        {
            var b = new byte[40];
            int block = ch * bits / 8;
            BitConverter.GetBytes((ushort)0xFFFE).CopyTo(b, 0);
            BitConverter.GetBytes((ushort)ch).CopyTo(b, 2);
            BitConverter.GetBytes(rate).CopyTo(b, 4);
            BitConverter.GetBytes(rate * block).CopyTo(b, 8);
            BitConverter.GetBytes((ushort)block).CopyTo(b, 12);
            BitConverter.GetBytes((ushort)bits).CopyTo(b, 14);
            BitConverter.GetBytes((ushort)22).CopyTo(b, 16);
            BitConverter.GetBytes((ushort)validBits).CopyTo(b, 18);
            BitConverter.GetBytes(mask).CopyTo(b, 20);
            PcmSubFormat.ToByteArray().CopyTo(b, 24);
            return b;
        }

        public static string SwdId(string deviceId)
        {
            return @"\\?\SWD#MMDEVAPI#" + deviceId + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        }

        /// <summary>
        /// Runs device-topology / KS work on an MTA thread. The CLR caches the topology objects per COM
        /// apartment: once one STA (the UI thread) has used them, the same query from another STA (the
        /// switch thread) fails until the first one ends. Doing all of it in the MTA makes every caller agree.
        /// </summary>
        static T OnMta<T>(Func<T> work)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA) return work();
            T result = default(T); Exception error = null;
            var th = new Thread(() => { try { result = work(); } catch (Exception e) { error = e; } }) { IsBackground = true };
            th.SetApartmentState(ApartmentState.MTA);
            th.Start();
            if (!th.Join(15000)) throw new TimeoutException("audio output check timed out");
            if (error != null) throw error;
            return result;
        }

        public static List<uint> SupportedLayouts(string deviceId)
        {
            string error;
            return SupportedLayouts(deviceId, out error);
        }

        /// <summary>Layouts the output accepts. error is set (and the list empty) when the check itself failed.</summary>
        public static List<uint> SupportedLayouts(string deviceId, out string error)
        {
            error = null;
            if (Demo.On) return new List<uint> { 0x3, 0x3F, 0x60F, 0x63F };
            try { return OnMta(() => SupportedLayoutsCore(deviceId)); }
            catch (Exception e) { error = e.Message; return new List<uint>(); }
        }

        static List<uint> SupportedLayoutsCore(string deviceId)
        {
            var list = new List<uint>();
            var d = Audio.OpenDevice(deviceId);
            if (d == null) throw new InvalidOperationException("output not found");
            try
            {
                IKsFormatSupportAF ks = GetFormatSupport(d);
                if (ks == null) throw new InvalidOperationException("Windows does not report which formats this output accepts");
                foreach (var li in Layouts.Where(x => !x.Hidden))
                {
                    if (KsSupported(ks, li.Mask, 16, 32000) || KsSupported(ks, li.Mask, 16, 44100) || KsSupported(ks, li.Mask, 16, 48000))
                        list.Add(li.Mask);
                }
            }
            finally { Marshal.ReleaseComObject(d); }
            return list;
        }

        static IKsFormatSupportAF GetFormatSupport(Audio.IMMDevice d)
        {
            object o;
            var iid = IidDeviceTopology;
            int hr = d.Activate(ref iid, 1, IntPtr.Zero, out o);
            if (hr != 0 || o == null) return null;
            var topo = (IDeviceTopologyAF)o;
            IConnectorAF c, other;
            if (topo.GetConnector(0, out c) != 0 || c == null) return null;
            if (c.GetConnectedTo(out other) != 0 || other == null) return null;

            var queue = new Queue<IPartAF>();
            queue.Enqueue((IPartAF)other);
            var seen = new HashSet<string>();
            var ksIid = IidKsFormatSupport;
            for (int guard = 0; queue.Count > 0 && guard < 200; guard++)
            {
                var part = queue.Dequeue();
                IntPtr gid; part.GetGlobalId(out gid);
                string g = gid == IntPtr.Zero ? "" : Marshal.PtrToStringUni(gid);
                if (gid != IntPtr.Zero) Marshal.FreeCoTaskMem(gid);
                if (!seen.Add(g)) continue;
                int pt; part.GetPartType(out pt);
                object ko;
                if (part.Activate(1, ref ksIid, out ko) == 0 && ko != null) return (IKsFormatSupportAF)ko;
                if (pt == 0)
                {
                    var con = part as IConnectorAF;
                    bool isc; IConnectorAF to;
                    if (con != null && con.IsConnected(out isc) == 0 && isc && con.GetConnectedTo(out to) == 0 && to != null)
                        queue.Enqueue((IPartAF)to);
                }
                IntPtr lp;
                if (part.EnumPartsIncoming(out lp) == 0 && lp != IntPtr.Zero)
                {
                    var pl = (IPartsListAF)Marshal.GetObjectForIUnknown(lp);
                    Marshal.Release(lp);
                    uint n; pl.GetCount(out n);
                    for (uint i = 0; i < n; i++)
                    {
                        IPartAF pp;
                        if (pl.GetPart(i, out pp) == 0 && pp != null) queue.Enqueue(pp);
                    }
                }
            }
            return null;
        }

        static bool KsSupported(IKsFormatSupportAF ks, uint mask, int bits, int rate)
        {
            int ch = (int)PopCount(mask);
            var wfx = BuildWfx(ch, rate, bits, bits, mask);
            var buf = new byte[64 + wfx.Length];
            BitConverter.GetBytes(buf.Length).CopyTo(buf, 0);
            KsDataTypeAudio.ToByteArray().CopyTo(buf, 16);
            PcmSubFormat.ToByteArray().CopyTo(buf, 32);
            KsSpecifierWaveFormatEx.ToByteArray().CopyTo(buf, 48);
            wfx.CopyTo(buf, 64);
            IntPtr p = Marshal.AllocCoTaskMem(buf.Length);
            try
            {
                Marshal.Copy(buf, 0, p, buf.Length);
                int ok;
                int hr = ks.IsFormatSupported(p, (uint)buf.Length, out ok);
                return hr == 0 && ok != 0;
            }
            finally { Marshal.FreeCoTaskMem(p); }
        }

        // ---------------- spatial audio ----------------
        static HashSet<string> installedCodecs;
        static readonly object codecLock = new object();

        public static void RefreshSpatialCache()
        {
            lock (codecLock) installedCodecs = null;
        }

        static HashSet<string> InstalledSpatialCodecs()
        {
            lock (codecLock)
            {
                if (installedCodecs != null) return installedCodecs;
                var set = new HashSet<string>();
                try
                {
                    using (var root = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
                    {
                        if (root != null)
                        {
                            foreach (var name in root.GetSubKeyNames())
                            {
                                try
                                {
                                    using (var pkg = root.OpenSubKey(name))
                                    {
                                        if (pkg == null) continue;
                                        var folder = pkg.GetValue("PackageRootFolder") as string;
                                        if (string.IsNullOrEmpty(folder)) continue;
                                        var manifest = Path.Combine(folder, "AppxManifest.xml");
                                        if (!File.Exists(manifest)) continue;
                                        var doc = new XmlDocument();
                                        doc.Load(manifest);
                                        var exts = doc.SelectNodes("//*[local-name()='Extension']");
                                        if (exts == null) continue;
                                        foreach (XmlNode en in exts)
                                        {
                                            var el = en as XmlElement;
                                            if (el == null || !string.Equals(el.GetAttribute("Category"), "windows.mediaPlayback", StringComparison.OrdinalIgnoreCase)) continue;
                                            var codecs = el.SelectNodes(".//*[local-name()='Codec']");
                                            if (codecs == null) continue;
                                            foreach (XmlNode cn in codecs)
                                            {
                                                var ce = cn as XmlElement;
                                                if (ce == null) continue;
                                                var g = NormGuid(ce.GetAttribute("Name"));
                                                if (g != null) set.Add(g);
                                            }
                                        }
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { }
                installedCodecs = set;
                return set;
            }
        }

        public static List<SpatialMode> AvailableSpatial(string deviceId)
        {
            var list = new List<SpatialMode> { new SpatialMode { Guid = OffGuid, Name = "Off" } };
            if (Demo.On)
            {
                list.Add(new SpatialMode { Guid = GuidSonic, Name = "Windows Sonic for Headphones" });
                list.Add(new SpatialMode { Guid = GuidAtmosHomeTheater, Name = "Dolby Atmos for Home Theater" });
                return list;
            }
            try
            {
                var cfg = WinAudio.SpatialAudioDeviceConfiguration.GetForDeviceId(SwdId(deviceId));
                if (cfg == null || !cfg.IsSpatialAudioSupported) return list;
                var installed = InstalledSpatialCodecs();
                var seen = new HashSet<string>();
                foreach (var m in KnownSpatial)
                {
                    bool installedProvider = m.Guid == GuidSonic || installed.Contains(m.Guid);
                    if (!installedProvider) continue;
                    bool supported = false;
                    try { supported = cfg.IsSpatialAudioFormatSupported(m.Guid); } catch { }
                    if (supported) { list.Add(new SpatialMode { Guid = m.Guid, Name = m.Name }); seen.Add(m.Guid); }
                }
                foreach (var g in installed)
                {
                    if (seen.Contains(g)) continue;
                    bool supported = false;
                    try { supported = cfg.IsSpatialAudioFormatSupported(g); } catch { }
                    if (supported) list.Add(new SpatialMode { Guid = g, Name = g });
                }
            }
            catch { }
            return list;
        }

        public static SpatialWriteResult WriteSpatialReal(string deviceId, string subtype)
        {
            if (Demo.On) return new SpatialWriteResult { Succeeded = true, Status = "Succeeded" };
            string g = NormGuid(subtype) ?? OffGuid;
            try
            {
                var cfg = WinAudio.SpatialAudioDeviceConfiguration.GetForDeviceId(SwdId(deviceId));
                if (cfg == null) return new SpatialWriteResult { Succeeded = false, Status = "NotSupportedOnAudioEndpoint" };
                var op = cfg.SetDefaultSpatialAudioFormatAsync(g);
                var until = DateTime.UtcNow.AddSeconds(10);
                while (op.Status == WinFoundation.AsyncStatus.Started && DateTime.UtcNow < until) Thread.Sleep(20);
                if (op.Status != WinFoundation.AsyncStatus.Completed)
                {
                    string st = op.Status.ToString();
                    try { if (op.ErrorCode != null && !string.IsNullOrEmpty(op.ErrorCode.Message)) st += ": " + op.ErrorCode.Message; } catch { }
                    return new SpatialWriteResult { Succeeded = false, Status = st };
                }
                var r = op.GetResults();
                string status = r.Status.ToString();
                return new SpatialWriteResult { Succeeded = status == "Succeeded", Status = status };
            }
            catch (Exception e)
            {
                return new SpatialWriteResult { Succeeded = false, Status = "UnknownError: " + e.Message };
            }
        }

        static int KsCheckRateBits(string deviceId, uint mask, int rate, int bits, int validBits)
        {
            try { return OnMta(() => KsCheckRateBitsCore(deviceId, mask, rate, bits)); }
            catch { return -1; }
        }

        static int KsCheckRateBitsCore(string deviceId, uint mask, int rate, int bits)
        {
            var d = Audio.OpenDevice(deviceId);
            if (d == null) return -1;
            try
            {
                var ks = GetFormatSupport(d);
                if (ks == null) return -1;
                return KsSupported(ks, mask, bits, rate) ? 1 : 0;
            }
            catch { return -1; }
            finally { Marshal.ReleaseComObject(d); }
        }

        public static int WriteFormatReal(string deviceId, uint mask, AudioFormatState current)
        {
            if (Demo.On) return 0;
            int rate = current != null && current.Rate > 0 ? current.Rate : 48000;
            int bits = current != null && current.Bits > 0 ? current.Bits : 16;
            int valid = current != null && current.ValidBits > 0 ? current.ValidBits : bits;
            int chosenRate = 0, chosenBits = 0, chosenValid = 0;
            // Prefer the current rate/bits when the KS test accepts them with the new channel count.
            if (current != null && current.Rate > 0 && current.Bits > 0 && KsCheckRateBits(deviceId, mask, rate, bits, valid) == 1)
            {
                chosenRate = rate; chosenBits = bits; chosenValid = valid;
            }
            else if (KsCheckRateBits(deviceId, mask, 48000, 16, 16) != 0)
            {
                chosenRate = 48000; chosenBits = 16; chosenValid = 16;
            }
            else if (KsCheckRateBits(deviceId, mask, 32000, 16, 16) == 1)
            {
                chosenRate = 32000; chosenBits = 16; chosenValid = 16;
            }
            else if (KsCheckRateBits(deviceId, mask, 44100, 16, 16) == 1)
            {
                chosenRate = 44100; chosenBits = 16; chosenValid = 16;
            }
            else
            {
                chosenRate = current != null && current.Rate > 0 ? current.Rate : 48000;
                chosenBits = current != null && current.Bits > 0 ? current.Bits : 16;
                chosenValid = current != null && current.ValidBits > 0 ? current.ValidBits : chosenBits;
            }
            var wfx = BuildWfx(mask, chosenRate, chosenBits, chosenValid);
            IntPtr p = Marshal.AllocCoTaskMem(wfx.Length);
            Audio.IPolicyConfig pc = null;
            try
            {
                Marshal.Copy(wfx, 0, p, wfx.Length);
                pc = Audio.CreatePolicyConfig();
                return pc.SetDeviceFormat(deviceId, p, IntPtr.Zero);
            }
            catch { return unchecked((int)0x80004005); }
            finally
            {
                Marshal.FreeCoTaskMem(p);
                if (pc != null) Marshal.ReleaseComObject(pc);
            }
        }

        public static int WriteRawFormatReal(string deviceId, byte[] blob)
        {
            if (Demo.On) return 0;
            if (blob == null) return unchecked((int)0x80070057);
            IntPtr p = Marshal.AllocCoTaskMem(blob.Length);
            Audio.IPolicyConfig pc = null;
            try
            {
                Marshal.Copy(blob, 0, p, blob.Length);
                pc = Audio.CreatePolicyConfig();
                return pc.SetDeviceFormat(deviceId, p, IntPtr.Zero);
            }
            catch { return unchecked((int)0x80004005); }
            finally
            {
                Marshal.FreeCoTaskMem(p);
                if (pc != null) Marshal.ReleaseComObject(pc);
            }
        }

        public static int WriteMasksReal(string deviceId, uint? physical, uint? fullRange)
        {
            if (Demo.On) return 0;
            Audio.IPolicyConfig pc = null;
            try
            {
                pc = Audio.CreatePolicyConfig();
                if (physical.HasValue)
                {
                    var k = PhysicalKey;
                    var v = new Audio.PropVariant { vt = 19, u4 = physical.Value };
                    int hr = pc.SetPropertyValue(deviceId, 0, ref k, ref v);
                    if (hr != 0) return hr;
                }
                if (fullRange.HasValue)
                {
                    var k = FullRangeKey;
                    var v = new Audio.PropVariant { vt = 19, u4 = fullRange.Value };
                    int hr = pc.SetPropertyValue(deviceId, 0, ref k, ref v);
                    if (hr != 0) return hr;
                }
                return 0;
            }
            catch { return unchecked((int)0x80004005); }
            finally { if (pc != null) Marshal.ReleaseComObject(pc); }
        }

        public static readonly IAudioBackend RealBackend = new RealAudioBackend();

        class RealAudioBackend : IAudioBackend
        {
            public AudioFormatState Read(string deviceId) { return AudioFormat.Read(deviceId); }
            public AudioCaps Caps(string deviceId) { return AudioFormat.CapsFor(deviceId); }
            public SpatialWriteResult WriteSpatial(string deviceId, string subtype) { return WriteSpatialReal(deviceId, subtype); }
            public int WriteFormat(string deviceId, uint mask, AudioFormatState current) { return WriteFormatReal(deviceId, mask, current); }
            public int WriteFormatBlob(string deviceId, byte[] blob) { return WriteRawFormatReal(deviceId, blob); }
            public int WriteMasks(string deviceId, uint? physical, uint? fullRange) { return WriteMasksReal(deviceId, physical, fullRange); }
            public void Wait(int ms) { if (!Demo.On) Thread.Sleep(ms); }
            public DateTime Now { get { return DateTime.UtcNow; } }
        }

        // ---------------- COM interop (device topology / KS format support) ----------------
        [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IDeviceTopologyAF
        {
            [PreserveSig] int GetConnectorCount(out uint n);
            [PreserveSig] int GetConnector(uint i, out IConnectorAF c);
        }

        [ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IConnectorAF
        {
            [PreserveSig] int GetType(out int t);
            [PreserveSig] int GetDataFlow(out int f);
            [PreserveSig] int ConnectTo(IntPtr c);
            [PreserveSig] int Disconnect();
            [PreserveSig] int IsConnected(out bool b);
            [PreserveSig] int GetConnectedTo(out IConnectorAF c);
        }

        [ComImport, Guid("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IPartAF
        {
            [PreserveSig] int GetName(out IntPtr n);
            [PreserveSig] int GetLocalId(out uint id);
            [PreserveSig] int GetGlobalId(out IntPtr g);
            [PreserveSig] int GetPartType(out int t);
            [PreserveSig] int GetSubType(out Guid g);
            [PreserveSig] int GetControlInterfaceCount(out uint c);
            [PreserveSig] int GetControlInterface(uint i, out IntPtr c);
            [PreserveSig] int EnumPartsIncoming(out IntPtr p);
            [PreserveSig] int EnumPartsOutgoing(out IntPtr p);
            [PreserveSig] int GetTopologyObject(out IntPtr t);
            [PreserveSig] int Activate(int ctx, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        }

        [ComImport, Guid("6DAA848C-5EB0-45CC-AEA5-998A2CDA1FFB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IPartsListAF
        {
            [PreserveSig] int GetCount(out uint n);
            [PreserveSig] int GetPart(uint i, out IPartAF p);
        }

        [ComImport, Guid("3CB4A69D-BB6F-4D2B-95B7-452D2C155DB5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IKsFormatSupportAF
        {
            [PreserveSig] int IsFormatSupported(IntPtr ksFormat, uint cb, out int supported);
            [PreserveSig] int GetDevicePreferredFormat(out IntPtr f);
        }
    }
}

