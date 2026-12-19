// =====================================================================================
//  MusicBridge.cs: Unity <-> Ableton Live bridge (single file, zero dependencies)
//
//  ONE core, THREE use cases, none traded away for another:
//    * PERFORMANCE : Live backend runs in the editor AND in standalone builds on the same
//                    (or a networked) machine. Game state drives Live, Live's beats/analysis
//                    drive the game.
//    * AUTHORING   : Window > Music Bridge mirrors your Live set (tracks/clips/scenes),
//                    fires clips, probes device parameters and writes mappings straight into
//                    the scene's MusicBridge. Manifest saves to JSON.
//    * SHIPPING    : Baked backend plays exported stems with sample-accurate, beat-quantized
//                    scene/clip launching using Unity audio. Auto mode uses Live when it is
//                    present and silently falls back to Baked when it is not.
//  Game code only ever talks to MusicBridge / GameVars, never to a backend directly.
//
//  SETUP
//   1. Install AbletonOSC (github.com/ideoforms/AbletonOSC) into Live's "MIDI Remote Scripts"
//      folder, then Live > Preferences > Link/Tempo/MIDI > Control Surface = AbletonOSC.
//   2. Put this file anywhere in Assets/ (it MUST stay named MusicBridge.cs).
//   3. Add a MusicBridge component to an empty GameObject. Press Play. Window > Music Bridge.
//
//  GAME CODE
//      GameVars.Set("health", 0.4f);           // mapped to Live params via the mappings list
//      MusicBridge.Trigger("boss_start");      // runs matching EventTriggers
//      MusicBridge.FireScene(3, Quantize.Bar);
//      MusicBridge.Beat += b => ...;  MusicBridge.Bar += b => ...;
//      float p = MusicBridge.BeatPhase;        // 0..1 inside the current beat (for visuals)
//      MusicAnalysis.Rms / Low / Mid / High / Onset
//
//  ANALYSIS FROM LIVE (optional): a Max for Live device sends OSC to <host>:11001
//      /mb/analysis  rms low mid high      (floats 0..1)
//      /mb/onset     strength              (float 0..1)
//  When the Baked backend is active, analysis is computed inside Unity from the mix.
//
//  BAKED STEM NAMING (for the editor's "Build Baked Set"): S{scene}_T{track}_{anything}.wav
//      e.g. S0_T0_Drums.wav  S0_T1_Bass.wav  S1_T0_DrumsBoss.wav   (clip slot == scene index)
//  Baked parameter convention: device 0, parameter 0 = volume (0..1),
//      parameter 1 = low-pass cutoff Hz (10..22000), parameter 2 = pitch (0.5..2).
// =====================================================================================

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
#if UNITY_EDITOR
using System.Text.RegularExpressions;
using UnityEditor;
#endif

namespace MusicBridgeKit
{
    // ---------------------------------------------------------------------------------
    //  Shared enums
    // ---------------------------------------------------------------------------------
    public enum Quantize { None, Beat, Bar, TwoBars, FourBars }
    public enum MapDirection { GameToMusic, MusicToGame, Both }
    public enum TriggerAction { FireScene, FireClip, StopTrack, Play, Stop, SetTempo }
    public enum BackendMode { Auto, LiveOnly, BakedOnly }

    public static class QuantizeUtil
    {
        public static int Beats(Quantize q, int beatsPerBar)
        {
            switch (q)
            {
                case Quantize.Beat: return 1;
                case Quantize.Bar: return beatsPerBar;
                case Quantize.TwoBars: return beatsPerBar * 2;
                case Quantize.FourBars: return beatsPerBar * 4;
                default: return 0;
            }
        }

        // Ableton's clip_trigger_quantization enum
        public static int ToLive(Quantize q)
        {
            switch (q)
            {
                case Quantize.Beat: return 7;     // 1/4
                case Quantize.Bar: return 4;      // 1 bar
                case Quantize.TwoBars: return 3;  // 2 bars
                case Quantize.FourBars: return 2; // 4 bars
                default: return 0;                // none
            }
        }
    }

    // ---------------------------------------------------------------------------------
    //  Game variable registry: the only thing gameplay code needs to know about
    // ---------------------------------------------------------------------------------
    public static class GameVars
    {
        static readonly Dictionary<string, float> Values = new Dictionary<string, float>();
        public static event Action<string, float> Changed;

        public static void Set(string key, float value)
        {
            if (string.IsNullOrEmpty(key)) return;
            Values[key] = value;
            Changed?.Invoke(key, value);
        }

        public static float Get(string key, float fallback = 0f)
        {
            float v;
            return Values.TryGetValue(key, out v) ? v : fallback;
        }

        public static bool TryGet(string key, out float value)
        {
            if (string.IsNullOrEmpty(key)) { value = 0; return false; }
            return Values.TryGetValue(key, out value);
        }

        public static void Clear() { Values.Clear(); Changed = null; }
    }

    // ---------------------------------------------------------------------------------
    //  Audio analysis exposed to the game (from Live via M4L, or computed in Unity when baked)
    // ---------------------------------------------------------------------------------
    public static class MusicAnalysis
    {
        public static float Rms, Low, Mid, High, Onset;
        public static event Action<float> OnOnset;
        public static void RaiseOnset(float strength)
        {
            Onset = Mathf.Max(Onset, strength);
            OnOnset?.Invoke(strength);
        }
        public static void Reset() { Rms = Low = Mid = High = Onset = 0f; OnOnset = null; }
    }

    // ---------------------------------------------------------------------------------
    //  Serializable manifest data
    // ---------------------------------------------------------------------------------
    [Serializable]
    public class ParamMapping
    {
        public string name = "New Mapping";
        public string gameVariable = "";
        public MapDirection direction = MapDirection.GameToMusic;
        public int track, device, parameter;
        public float gameMin = 0f, gameMax = 1f;
        public float musicMin = 0f, musicMax = 1f;
        public AnimationCurve curve = AnimationCurve.Linear(0, 0, 1, 1);
        [Range(0f, 0.99f)] public float smoothing = 0.1f;

        [NonSerialized] public float current, lastSent = float.NaN, lastFromMusic = float.NaN, lastSendTime = -10f;
        [NonSerialized] public bool init;
    }

    [Serializable]
    public class EventTrigger
    {
        public string eventName = "event";
        public TriggerAction action = TriggerAction.FireScene;
        public int track, index;
        public float value = 120f;
        public Quantize quantize = Quantize.Bar;
    }

    [Serializable]
    public class SceneMapping
    {
        public string unityScene = "";
        public int musicScene = 0;
        public Quantize quantize = Quantize.Bar;
        public bool stopMusicIfNone = false;
    }

    [Serializable]
    public class BakedStem
    {
        public int track;
        public string name;
        public AudioClip clip; // null clip == "stop this track" in that scene
    }

    [Serializable]
    public class BakedScene
    {
        public int scene;
        public string name;
        public List<BakedStem> stems = new List<BakedStem>();
    }

    [Serializable]
    public class MusicManifest
    {
        public List<ParamMapping> mappings = new List<ParamMapping>();
        public List<EventTrigger> triggers = new List<EventTrigger>();
        public List<SceneMapping> sceneMappings = new List<SceneMapping>();
        public float bakedTempo = 120f;
        public int bakedBeatsPerBar = 4;
        [Tooltip("Baked launch commit window in seconds. Raise toward 0.25 if frame hitches make stem swaps land late.")]
        public float bakedLookaheadSeconds = 0.1f;
    }

    // ---------------------------------------------------------------------------------
    //  Minimal OSC codec (messages + bundles; i f s d h b T F N)
    // ---------------------------------------------------------------------------------
    public class OscMessage
    {
        public string Address;
        public object[] Args = new object[0];

        public float F(int i)
        {
            if (i < 0 || i >= Args.Length || Args[i] == null) return 0f;
            object a = Args[i];
            if (a is float) return (float)a;
            if (a is int) return (int)a;
            if (a is double) return (float)(double)a;
            if (a is long) return (long)a;
            if (a is bool) return (bool)a ? 1f : 0f;
            return 0f;
        }
        public int I(int i) { return Mathf.RoundToInt(F(i)); }
        public string S(int i) { return (i >= 0 && i < Args.Length && Args[i] != null) ? Args[i].ToString() : ""; }
    }

    public static class Osc
    {
        public static byte[] Encode(string address, params object[] args)
        {
            var ms = new MemoryStream();
            WriteString(ms, address);
            var tags = new StringBuilder(",");
            foreach (var a in args)
            {
                if (a is int) tags.Append('i');
                else if (a is long) tags.Append('h');
                else if (a is float || a is double) tags.Append('f');
                else if (a is string) tags.Append('s');
                else if (a is bool) tags.Append((bool)a ? 'T' : 'F');
                else if (a == null) tags.Append('N');
                else throw new ArgumentException("Unsupported OSC arg type: " + (a == null ? "null" : a.GetType().Name));
            }
            WriteString(ms, tags.ToString());
            foreach (var a in args)
            {
                if (a is int) WriteInt(ms, (int)a);
                else if (a is long) WriteLong(ms, (long)a);
                else if (a is float) WriteFloat(ms, (float)a);
                else if (a is double) WriteFloat(ms, (float)(double)a);
                else if (a is string) WriteString(ms, (string)a);
            }
            return ms.ToArray();
        }

        static void WriteString(Stream s, string str)
        {
            var bytes = Encoding.UTF8.GetBytes(str);
            s.Write(bytes, 0, bytes.Length);
            int pad = 4 - (bytes.Length % 4); // always at least one null
            for (int i = 0; i < pad; i++) s.WriteByte(0);
        }
        static void WriteInt(Stream s, int v)
        {
            s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
        }
        static void WriteLong(Stream s, long v)
        {
            for (int i = 7; i >= 0; i--) s.WriteByte((byte)(v >> (i * 8)));
        }
        static void WriteFloat(Stream s, float f)
        {
            var b = BitConverter.GetBytes(f);
            if (BitConverter.IsLittleEndian) Array.Reverse(b);
            s.Write(b, 0, 4);
        }

        public static void Parse(byte[] b, int len, List<OscMessage> output)
        {
            try { ParseElement(b, 0, len, output); } catch { /* malformed packet: drop */ }
        }

        static void ParseElement(byte[] b, int start, int end, List<OscMessage> o)
        {
            if (end - start < 4) return;
            if (b[start] == (byte)'#')
            {
                int p = start + 16;
                while (p + 4 <= end)
                {
                    int size = ReadInt(b, p); p += 4;
                    if (size <= 0 || p + size > end) break;
                    ParseElement(b, p, p + size, o);
                    p += size;
                }
                return;
            }

            int pos = start;
            string addr = ReadString(b, ref pos, end);
            if (string.IsNullOrEmpty(addr) || addr[0] != '/') return;
            var args = new List<object>();
            bool bad = false;
            if (pos < end)
            {
                string tags = ReadString(b, ref pos, end);
                if (tags == null) return; // unterminated type-tag string: truncated packet, drop it
                if (!string.IsNullOrEmpty(tags) && tags[0] == ',')
                {
                    for (int i = 1; i < tags.Length; i++)
                    {
                        char t = tags[i];
                        if (t == 'i') { if (pos + 4 > end) { bad = true; break; } args.Add(ReadInt(b, pos)); pos += 4; }
                        else if (t == 'f') { if (pos + 4 > end) { bad = true; break; } args.Add(ReadFloat(b, pos)); pos += 4; }
                        else if (t == 's') { string str = pos < end ? ReadString(b, ref pos, end) : null; if (str == null) { bad = true; break; } args.Add(str); }
                        else if (t == 'h') { if (pos + 8 > end) { bad = true; break; } args.Add(ReadLong(b, pos)); pos += 8; }
                        else if (t == 'd') { if (pos + 8 > end) { bad = true; break; } args.Add(ReadDouble(b, pos)); pos += 8; }
                        else if (t == 'T') args.Add(true);
                        else if (t == 'F') args.Add(false);
                        else if (t == 'N') args.Add(null);
                        else if (t == 'b')
                        {
                            if (pos + 4 > end) { bad = true; break; }
                            int n = ReadInt(b, pos);
                            if (n < 0 || pos + 4 + ((n + 3) & ~3) > end) { bad = true; break; }
                            pos += 4 + ((n + 3) & ~3); args.Add(null);
                        }
                        else { bad = true; break; } // unknown type tag: we can't know its size, so drop the message
                    }
                    if (bad) return;
                }
            }
            o.Add(new OscMessage { Address = addr, Args = args.ToArray() });
        }

        static string ReadString(byte[] b, ref int pos, int end)
        {
            int s = pos;
            while (pos < end && b[pos] != 0) pos++;
            if (pos >= end) { pos = end; return null; } // unterminated string: truncated packet
            string str = Encoding.UTF8.GetString(b, s, pos - s);
            pos = s + ((pos - s + 4) & ~3);
            return str;
        }
        static int ReadInt(byte[] b, int p) { return (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; }
        static float ReadFloat(byte[] b, int p)
        {
            var t = new byte[] { b[p + 3], b[p + 2], b[p + 1], b[p] };
            if (!BitConverter.IsLittleEndian) Array.Reverse(t);
            return BitConverter.ToSingle(t, 0);
        }
        static long ReadLong(byte[] b, int p)
        {
            long v = 0; for (int i = 0; i < 8; i++) v = (v << 8) | b[p + i]; return v;
        }
        static double ReadDouble(byte[] b, int p) { return BitConverter.Int64BitsToDouble(ReadLong(b, p)); }
    }

    // ---------------------------------------------------------------------------------
    //  UDP socket + receive thread
    // ---------------------------------------------------------------------------------
    public sealed class OscLink : IDisposable
    {
        UdpClient _udp;
        Thread _rx;
        volatile bool _run;
        IPEndPoint _target;
        public readonly ConcurrentQueue<OscMessage> Inbox = new ConcurrentQueue<OscMessage>();
        public string LastError;
        // Diagnostics hook: raised for every outbound message before it hits the socket.
        public event Action<string, object[]> OnSend;

        public bool Open(string host, int sendPort, int listenPort, bool bindLoopbackOnly = false)
        {
            try
            {
                _target = new IPEndPoint(ResolveHost(host), sendPort);
                _udp = new UdpClient(new IPEndPoint(bindLoopbackOnly ? IPAddress.Loopback : IPAddress.Any, listenPort));
                try { _udp.Client.IOControl((IOControlCode)(-1744830452), new byte[] { 0 }, null); } catch { } // Windows: ignore ICMP resets
                _run = true;
                _rx = new Thread(RxLoop) { IsBackground = true, Name = "MusicBridge OSC RX" };
                _rx.Start();
                return true;
            }
            catch (Exception e) { LastError = e.Message; return false; }
        }

        static IPAddress ResolveHost(string host)
        {
            IPAddress ip;
            if (string.IsNullOrEmpty(host) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return IPAddress.Loopback;
            if (IPAddress.TryParse(host, out ip)) return ip;
            foreach (var a in Dns.GetHostAddresses(host))
                if (a.AddressFamily == AddressFamily.InterNetwork) return a; // our socket is IPv4
            throw new SocketException((int)SocketError.HostNotFound);
        }

        void RxLoop()
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            var list = new List<OscMessage>();
            while (_run)
            {
                try
                {
                    var data = _udp.Receive(ref ep);
                    list.Clear();
                    Osc.Parse(data, data.Length, list);
                    for (int i = 0; i < list.Count; i++) Inbox.Enqueue(list[i]);
                }
                catch (SocketException) { if (!_run) break; Thread.Sleep(5); }
                catch (ObjectDisposedException) { break; }
                catch (Exception) { if (!_run) break; }
            }
        }

        public void Send(string address, params object[] args)
        {
            if (OnSend != null) OnSend(address, args);
            if (_udp == null) return;
            try { var b = Osc.Encode(address, args); _udp.Send(b, b.Length, _target); }
            catch (Exception e) { LastError = e.Message; }
        }

        public void Dispose()
        {
            _run = false;
            try { if (_udp != null) _udp.Close(); } catch { }
            _udp = null;
        }
    }

    // ---------------------------------------------------------------------------------
    //  Backend contract: game code never sees anything but this
    // ---------------------------------------------------------------------------------
    public interface IMusicBackend
    {
        string Name { get; }
        bool IsConnected { get; }
        bool IsPlaying { get; }
        float Tempo { get; set; }
        int BeatsPerBar { get; }
        int BeatIndex { get; }
        event Action<int> OnBeat;
        event Action<int> OnBar;

        void Connect();
        void Disconnect();
        void Tick(); // call every frame on the main thread

        void Play();
        void Stop();
        void FireScene(int scene, Quantize q);
        void FireClip(int track, int clip, Quantize q);
        void StopTrack(int track, Quantize q);
        void SetParameter(int track, int device, int parameter, float value);
    }

    // ---------------------------------------------------------------------------------
    //  LIVE backend: talks to Ableton through AbletonOSC
    // ---------------------------------------------------------------------------------
    public sealed class LiveBackend : IMusicBackend
    {
        public string Host = "127.0.0.1";
        public int SendPort = 11000, ListenPort = 11001;
        public bool BindLoopbackOnly = false;

        static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        static double Now { get { return Clock.Elapsed.TotalSeconds; } }

        OscLink _link;
        bool _connected, _playing;
        float _tempo = 120f;
        int _bpb = 4, _beat;
        double _lastRx, _lastPing;
        public struct ParameterKey : IEquatable<ParameterKey>
        {
            public readonly int Track, Device, Parameter;
            public ParameterKey(int track, int device, int parameter) { Track = track; Device = device; Parameter = parameter; }
            public bool Equals(ParameterKey o) { return Track == o.Track && Device == o.Device && Parameter == o.Parameter; }
            public override bool Equals(object o) { return o is ParameterKey && Equals((ParameterKey)o); }
            public override int GetHashCode() { unchecked { int h = Track; h = (h * 397) ^ Device; h = (h * 397) ^ Parameter; return h; } }
        }
        readonly HashSet<ParameterKey> _listened = new HashSet<ParameterKey>();

        // mirror of the Live set, used by the editor window
        public List<string> TrackNames = new List<string>();
        public int SceneCount;
        public Dictionary<int, string[]> ClipNames = new Dictionary<int, string[]>();
        public int MirrorVersion;
        public string LastError { get { return _link != null ? _link.LastError : null; } }

        public string Name { get { return "Live"; } }
        public bool IsConnected { get { return _connected; } }
        public bool IsPlaying { get { return _playing; } }
        public int BeatsPerBar { get { return _bpb; } }
        public int BeatIndex { get { return _beat; } }
        public float Tempo
        {
            get { return _tempo; }
            set { _tempo = value; if (_link != null) _link.Send("/live/song/set/tempo", value); }
        }

        public event Action<int> OnBeat;
        public event Action<int> OnBar;
        public event Action<bool> OnConnectionChanged;
        public event Action<int, int, int, float> OnParameter;
        public event Action<OscMessage> OnRaw;

        public void Connect()
        {
            if (_link != null) return;
            _link = new OscLink();
            if (!_link.Open(Host, SendPort, ListenPort, BindLoopbackOnly))
            {
                Debug.LogWarning("[MusicBridge] Could not open OSC ports: " + _link.LastError);
                _link.Dispose(); _link = null; return;
            }
            _lastPing = -10;
        }

        public void Disconnect()
        {
            if (_link == null) return;
            if (_connected)
            {
                _link.Send("/live/song/stop_listen/beat");
                _link.Send("/live/song/stop_listen/is_playing");
                _link.Send("/live/song/stop_listen/tempo");
                foreach (ParameterKey k in _listened)
                    _link.Send("/live/device/stop_listen/parameter/value", k.Track, k.Device, k.Parameter);
            }
            _link.Dispose(); _link = null;
            SetConnected(false);
        }

        void SetConnected(bool c)
        {
            if (_connected == c) return;
            _connected = c;
            if (c)
            {
                _link.Send("/live/song/start_listen/beat");
                _link.Send("/live/song/start_listen/is_playing");
                _link.Send("/live/song/start_listen/tempo");
                _link.Send("/live/song/get/tempo");
                _link.Send("/live/song/get/is_playing");
                _link.Send("/live/song/get/signature_numerator");
                RequestMirror();
                foreach (ParameterKey k in _listened) SendListen(k);
            }
            if (OnConnectionChanged != null) OnConnectionChanged(c);
        }

        public void RequestMirror()
        {
            if (_link == null) return;
            _link.Send("/live/song/get/track_names");
            _link.Send("/live/song/get/num_scenes");
        }

        public void Tick()
        {
            if (_link == null) return;
            double now = Now;
            OscMessage m;
            while (_link.Inbox.TryDequeue(out m))
            {
                // Only AbletonOSC traffic proves Live is there. Analysis packets (/mb/*)
                // can arrive while Live's OSC surface is down and must not fake a connection.
                if (m.Address != null && m.Address.StartsWith("/live/", StringComparison.Ordinal))
                {
                    _lastRx = now;
                    if (!_connected) SetConnected(true);
                }
                Handle(m);
            }
            if (!_connected)
            {
                if (now - _lastPing > 1.0) { _lastPing = now; _link.Send("/live/song/get/tempo"); }
            }
            else
            {
                if (now - _lastPing > 2.0) { _lastPing = now; _link.Send("/live/song/get/tempo"); }
                if (now - _lastRx > 6.0) SetConnected(false);
            }
        }

        void Handle(OscMessage m)
        {
            if (m.Args.Length == 0) { if (OnRaw != null) OnRaw(m); return; }
            switch (m.Address)
            {
                case "/live/song/get/beat":
                    {
                        _beat = m.I(0);
                        if (OnBeat != null) OnBeat(_beat);
                        if (_bpb > 0 && _beat % _bpb == 0 && OnBar != null) OnBar(_beat / _bpb);
                        break;
                    }
                case "/live/song/get/tempo": _tempo = m.F(0); break;
                case "/live/song/get/is_playing": _playing = m.I(0) != 0; break;
                case "/live/song/get/signature_numerator": _bpb = Mathf.Max(1, m.I(0)); break;
                case "/live/song/get/num_scenes": SceneCount = m.I(0); MirrorVersion++; break;
                case "/live/song/get/track_names":
                    {
                        TrackNames.Clear();
                        for (int i = 0; i < m.Args.Length; i++) TrackNames.Add(m.S(i));
                        ClipNames.Clear();
                        for (int t = 0; t < TrackNames.Count; t++) _link.Send("/live/track/get/clips/name", t);
                        MirrorVersion++;
                        break;
                    }
                case "/live/track/get/clips/name":
                    {
                        int t = m.I(0);
                        var names = new string[Mathf.Max(0, m.Args.Length - 1)];
                        for (int i = 0; i < names.Length; i++) names[i] = (m.Args[i + 1] == null) ? "" : m.S(i + 1);
                        ClipNames[t] = names;
                        MirrorVersion++;
                        break;
                    }
                case "/live/device/get/parameter/value":
                    if (OnParameter != null) OnParameter(m.I(0), m.I(1), m.I(2), m.F(3));
                    break;
            }
            if (OnRaw != null) OnRaw(m);
        }

        // --- control -----------------------------------------------------------------
        public void Play() { Send("/live/song/start_playing"); }
        public void Stop() { Send("/live/song/stop_playing"); }

        public void FireScene(int scene, Quantize q)
        {
            Send("/live/song/set/clip_trigger_quantization", QuantizeUtil.ToLive(q));
            Send("/live/scene/fire", scene);
        }
        public void FireClip(int track, int clip, Quantize q)
        {
            Send("/live/song/set/clip_trigger_quantization", QuantizeUtil.ToLive(q));
            Send("/live/clip/fire", track, clip);
        }
        public void StopTrack(int track, Quantize q)
        {
            Send("/live/song/set/clip_trigger_quantization", QuantizeUtil.ToLive(q));
            Send("/live/track/stop_all_clips", track);
        }
        public void SetParameter(int track, int device, int parameter, float value)
        {
            Send("/live/device/set/parameter/value", track, device, parameter, value);
        }

        public void RequestParameter(int track, int device, int parameter)
        {
            Send("/live/device/get/parameter/value", track, device, parameter);
        }

        public void ListenParameter(int track, int device, int parameter)
        {
            if (track < 0 || device < 0 || parameter < 0) return;
            var key = new ParameterKey(track, device, parameter);
            bool added = _listened.Add(key);
            if (added && _connected) SendListen(key); // idempotent: safe to call every frame
        }

        void SendListen(ParameterKey key)
        {
            Send("/live/device/start_listen/parameter/value", key.Track, key.Device, key.Parameter);
        }

        void Send(string address, params object[] args) { if (_link != null) _link.Send(address, args); }
    }

    // ---------------------------------------------------------------------------------
    //  BAKED backend: exported stems, sample-accurate beat-quantized launching (dspTime)
    // ---------------------------------------------------------------------------------
    public sealed class BakedBackend : IMusicBackend
    {
        sealed class Voice
        {
            public int track;
            public AudioSource a, b, cur;
            public AudioLowPassFilter fa, fb;
            public float vol = 1f, cut = 22000f, pitch = 1f;
            public double curStart;
            public bool hasPending;
            public AudioClip pendClip;
            public double pendTime;
        }

        readonly Transform _root;
        readonly List<BakedScene> _scenes;
        readonly Dictionary<int, Voice> _voices = new Dictionary<int, Voice>();
        float _tempo;
        int _bpb;
        bool _playing;
        double _t0;
        int _lastBeat = -1;

        public BakedBackend(Transform parent, List<BakedScene> scenes, float tempo, int beatsPerBar, double lookaheadSeconds = 0.1)
        {
            var go = new GameObject("MusicBridge_Baked");
            go.transform.SetParent(parent, false);
            _root = go.transform;
            _scenes = scenes; _tempo = Mathf.Max(1f, tempo); _bpb = Mathf.Max(1, beatsPerBar);
            Lookahead = Math.Max(0.02, Math.Min(0.5, lookaheadSeconds));
        }

        public string Name { get { return "Baked"; } }
        public bool IsConnected { get { return true; } }
        public bool IsPlaying { get { return _playing; } }
        public int BeatsPerBar { get { return _bpb; } }
        public int BeatIndex { get { return Mathf.Max(0, _lastBeat); } }
        public float Tempo { get { return _tempo; } set { /* baked tempo is fixed by the stems */ } }
        double BeatLen { get { return 60.0 / _tempo; } }

        public event Action<int> OnBeat;
        public event Action<int> OnBar;

        public void Connect() { }
        public void Disconnect() { StopAll(); }

        Voice GetVoice(int track)
        {
            Voice v;
            if (_voices.TryGetValue(track, out v)) return v;
            v = new Voice { track = track };
            v.a = MakeSource("Track" + track + "_A", out v.fa);
            v.b = MakeSource("Track" + track + "_B", out v.fb);
            _voices[track] = v;
            return v;
        }

        AudioSource MakeSource(string name, out AudioLowPassFilter lp)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_root, false);
            var s = go.AddComponent<AudioSource>();
            s.playOnAwake = false; s.loop = true; s.spatialBlend = 0f;
            lp = go.AddComponent<AudioLowPassFilter>();
            lp.cutoffFrequency = 22000f;
            return s;
        }

        void Apply(Voice v)
        {
            v.a.volume = v.b.volume = v.vol;
            v.a.pitch = v.b.pitch = v.pitch;
            v.fa.cutoffFrequency = v.fb.cutoffFrequency = v.cut;
        }

        public void Play()
        {
            if (_playing) return;
            _playing = true; _t0 = AudioSettings.dspTime + 0.1; _lastBeat = -1;
        }

        public void Stop() { StopAll(); }

        void StopAll()
        {
            foreach (var v in _voices.Values) { v.a.Stop(); v.b.Stop(); v.cur = null; v.hasPending = false; v.pendClip = null; }
            _playing = false; _lastBeat = -1;
        }

        double Boundary(Quantize q)
        {
            if (!_playing) { Play(); return _t0; }
            double now = AudioSettings.dspTime;
            int unit = QuantizeUtil.Beats(q, _bpb);
            if (unit == 0) return now + 0.05;
            double len = unit * BeatLen;
            double k = Math.Ceiling((now + Lookahead + 0.05 - _t0) / len);
            return _t0 + k * len;
        }

        // Launches are held as "pending" until just before their boundary, so a rapid re-launch simply
        // replaces the pending one. Nothing is ever scheduled and then re-scheduled or extended.
        readonly double Lookahead; // commit window before a boundary; raise toward 0.25 if hitches make swaps land late

        void Launch(int track, AudioClip clip, double t)
        {
            Voice v = GetVoice(track);
            // An earlier launch that is about to fire (boundary within the commit window) must be honored,
            // not replaced: the new launch then lands on the following boundary.
            if (v.hasPending && v.pendTime - AudioSettings.dspTime <= Lookahead + 0.05) CommitPending(v);
            v.hasPending = true; v.pendClip = clip; v.pendTime = t;
            if (t - AudioSettings.dspTime <= Lookahead) CommitPending(v);
        }

        void CommitPending(Voice v)
        {
            v.hasPending = false;
            AudioClip clip = v.pendClip;
            v.pendClip = null;
            Commit(v, clip, v.pendTime);
        }

        void Commit(Voice v, AudioClip clip, double t)
        {
            AudioSource old = v.cur;
            if (clip == null)
            {
                EndOld(v, old, t);
                v.cur = null; return;
            }
            AudioSource nx = (old == v.a) ? v.b : v.a;
            nx.Stop();
            nx.clip = clip; nx.loop = true;
            Apply(v);
            // If a frame hitch pushed the commit past the boundary, advance by whole
            // loop lengths so the stem enters in phase instead of restarting off-grid.
            if (t < AudioSettings.dspTime && clip.length > 0.01f)
            {
                double loops = Math.Ceiling((AudioSettings.dspTime - t) / clip.length);
                t += loops * clip.length;
            }
            nx.PlayScheduled(t);
            EndOld(v, old, t);
            v.cur = nx; v.curStart = t;
        }

        // A voice that was scheduled but hasn't begun (rapid re-launch) is cancelled outright;
        // a voice that is audible gets a scheduled end at the new launch boundary.
        void EndOld(Voice v, AudioSource old, double t)
        {
            if (old == null) return;
            if (AudioSettings.dspTime < v.curStart) old.Stop();
            else old.SetScheduledEndTime(t);
        }

        BakedScene FindScene(int scene)
        {
            for (int i = 0; i < _scenes.Count; i++) if (_scenes[i].scene == scene) return _scenes[i];
            return null;
        }

        public void FireScene(int scene, Quantize q)
        {
            BakedScene s = FindScene(scene);
            if (s == null) { Debug.LogWarning("[MusicBridge/Baked] No baked scene " + scene); return; }
            double t = Boundary(q);
            for (int i = 0; i < s.stems.Count; i++) Launch(s.stems[i].track, s.stems[i].clip, t);
        }

        public void FireClip(int track, int clip, Quantize q)
        {
            BakedScene s = FindScene(clip); // clip slot index == scene index
            if (s == null) { Debug.LogWarning("[MusicBridge/Baked] No baked scene " + clip + " for FireClip"); return; }
            for (int i = 0; i < s.stems.Count; i++)
                if (s.stems[i].track == track) { Launch(track, s.stems[i].clip, Boundary(q)); return; }
        }

        public void StopTrack(int track, Quantize q) { Launch(track, null, Boundary(q)); }

        public void SetParameter(int track, int device, int parameter, float value)
        {
            Voice v = GetVoice(track);
            if (parameter == 0) v.vol = Mathf.Clamp01(value);
            else if (parameter == 1) v.cut = Mathf.Clamp(value, 10f, 22000f);
            else if (parameter == 2) v.pitch = Mathf.Clamp(value, 0.5f, 2f);
            Apply(v);
        }

        public void Tick()
        {
            if (!_playing) return;
            double dspNow = AudioSettings.dspTime;
            foreach (var pv in _voices.Values)
                if (pv.hasPending && pv.pendTime - dspNow <= Lookahead) CommitPending(pv);
            int beat = (int)Math.Floor((AudioSettings.dspTime - _t0) / BeatLen);
            while (_lastBeat < beat)
            {
                _lastBeat++;
                if (_lastBeat < 0) continue;
                if (OnBeat != null) OnBeat(_lastBeat);
                if (_lastBeat % _bpb == 0 && OnBar != null) OnBar(_lastBeat / _bpb);
            }
        }
    }

    // ---------------------------------------------------------------------------------
    //  The component. Drop it on a GameObject. Owns whichever backend is active.
    // ---------------------------------------------------------------------------------
    [Serializable] public class IntEvent : UnityEvent<int> { }

    [DefaultExecutionOrder(-100)]
    [AddComponentMenu("Music Bridge/Music Bridge")]
    public class MusicBridge : MonoBehaviour
    {
        public static MusicBridge Instance { get; private set; }
        public static IMusicBackend Backend { get { return Instance != null ? Instance._active : null; } }
        public static LiveBackend Live { get { return Instance != null ? Instance._live : null; } }
        public static float BeatPhase { get; private set; }
        public static event Action<int> Beat;
        public static event Action<int> Bar;

        [Header("Backend")]
        public BackendMode mode = BackendMode.Auto;
        public string liveHost = "127.0.0.1";
        public int liveSendPort = 11000;
        public int liveListenPort = 11001;
        [Tooltip("Auto mode: seconds to wait for Live before falling back to baked audio")]
        public float fallbackAfterSeconds = 3f;
        public bool dontDestroyOnLoad = true;
        [Tooltip("Bind the OSC listen socket to 127.0.0.1 only. Leave off for LAN performer setups and Max for Live analysis from another machine.")]
        public bool bindLoopbackOnly = false;
        [Tooltip("Seconds added to visual beat phase timing. Positive values delay BeatPhase to match Live audio arriving through its own output buffer.")]
        public float visualLatencyOffsetSeconds = 0f;

        [Header("Manifest (StreamingAssets/MusicBridgeManifest.json)")]
        public bool loadManifestOnStart = false;

        [Header("Mappings")]
        public List<ParamMapping> mappings = new List<ParamMapping>();
        public List<EventTrigger> triggers = new List<EventTrigger>();
        public List<SceneMapping> sceneMappings = new List<SceneMapping>();

        [Header("Baked (shipping) backend")]
        public float bakedTempo = 120f;
        public int bakedBeatsPerBar = 4;
        [Tooltip("Baked launch commit window in seconds. Raise toward 0.25 if frame hitches make stem swaps land late.")]
        public float bakedLookaheadSeconds = 0.1f;
        public List<BakedScene> bakedScenes = new List<BakedScene>();

        [Header("Events")]
        public IntEvent onBeat = new IntEvent();
        public IntEvent onBar = new IntEvent();

        LiveBackend _live;
        BakedBackend _baked;
        IMusicBackend _active;
        int _currentScene = -1;
        float _startTime, _lastBeatTime, _beatLen = 0.5f;
        bool _hasBeat;
        readonly HashSet<string> _warnedVars = new HashSet<string>();
        float[] _out = new float[512], _spec = new float[512];
        float _prevRms;

        public static string ManifestPath { get { return Path.Combine(Application.streamingAssetsPath, "MusicBridgeManifest.json"); } }

        // ---- static convenience API ------------------------------------------------
        public static void Trigger(string eventName) { if (Instance != null) Instance.RunTrigger(eventName); }
        public static void FireScene(int scene, Quantize q = Quantize.Bar)
        {
            if (Instance == null) return;
            Instance._currentScene = scene;
            if (Instance._active != null) Instance._active.FireScene(scene, q);
        }
        public static void FireClip(int track, int clip, Quantize q = Quantize.Bar) { if (Backend != null) Backend.FireClip(track, clip, q); }
        public static void StopTrack(int track, Quantize q = Quantize.Bar) { if (Backend != null) Backend.StopTrack(track, q); }
        public static void Play() { if (Backend != null) Backend.Play(); }
        public static void Stop() { if (Backend != null) Backend.Stop(); }
        public static void SetTempo(float bpm) { if (Backend != null) Backend.Tempo = bpm; }

        // ---- lifecycle -------------------------------------------------------------
        // With domain reload disabled, statics survive between Play sessions. Clear them
        // at subsystem registration so GameVars, analysis and Beat/Bar subscribers from a
        // previous session never leak into the next one.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            Instance = null;
            Beat = null;
            Bar = null;
            BeatPhase = 0f;
            GameVars.Clear();
            MusicAnalysis.Reset();
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            if (dontDestroyOnLoad && transform.parent == null) DontDestroyOnLoad(gameObject);
        }

        void Start()
        {
            if (Instance != this) return;
            _startTime = Time.unscaledTime;
            if (loadManifestOnStart) LoadManifest();
#if UNITY_WEBGL && !UNITY_EDITOR
            if (mode != BackendMode.BakedOnly)
            {
                Debug.LogWarning("[MusicBridge] WebGL has no UDP sockets or threads: forcing BakedOnly. The Live backend needs a desktop or mobile build.");
                mode = BackendMode.BakedOnly;
            }
#endif

            if (mode != BackendMode.BakedOnly)
            {
                _live = new LiveBackend { Host = liveHost, SendPort = liveSendPort, ListenPort = liveListenPort, BindLoopbackOnly = bindLoopbackOnly };
                _live.OnBeat += b => { if (_active == _live) RaiseBeat(b); };
                _live.OnBar += b => { if (_active == _live) RaiseBar(b); };
                _live.OnParameter += HandleLiveParameter;
                _live.OnRaw += HandleLiveRaw;
                _live.Connect();
            }
            if (mode != BackendMode.LiveOnly && bakedScenes.Count > 0)
            {
                _baked = new BakedBackend(transform, bakedScenes, bakedTempo, bakedBeatsPerBar, bakedLookaheadSeconds);
                _baked.OnBeat += b => { if (_active == _baked) RaiseBeat(b); };
                _baked.OnBar += b => { if (_active == _baked) RaiseBar(b); };
                _baked.Connect();
            }

            SceneManager.sceneLoaded += OnSceneLoaded;
            ApplySceneMapping(SceneManager.GetActiveScene().name);
            SelectBackend();
        }

        void OnDestroy()
        {
            if (Instance != this) return;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            if (_live != null) _live.Disconnect();
            if (_baked != null) _baked.Disconnect();
            Instance = null;
        }

        void Update()
        {
            if (Instance != this) return;
            if (_live != null) _live.Tick();
            if (_baked != null) _baked.Tick();
            // Mappings added at runtime (or loaded from a manifest after Start) subscribe
            // here. ListenParameter is idempotent, so this costs a hash lookup per mapping.
            if (_live != null)
                for (int i = 0; i < mappings.Count; i++)
                    if (mappings[i].direction != MapDirection.GameToMusic)
                        _live.ListenParameter(mappings[i].track, mappings[i].device, mappings[i].parameter);
            SelectBackend();
            if (_active == null) return;

            PushMappings();
            UpdateAnalysis();

            float dt = Time.unscaledTime - _lastBeatTime - visualLatencyOffsetSeconds;
            BeatPhase = _hasBeat ? Mathf.Clamp01(dt / Mathf.Max(0.05f, _beatLen)) : 0f;
        }

        // ---- backend selection -----------------------------------------------------
        void SelectBackend()
        {
            IMusicBackend want = null;
            if (_live != null && _live.IsConnected) want = _live;
            else if (_baked != null && (_live == null || Time.unscaledTime - _startTime > fallbackAfterSeconds)) want = _baked;
            if (want != _active) SwitchTo(want);
        }

        void SwitchTo(IMusicBackend want)
        {
            IMusicBackend old = _active;
            if (old == _baked && _baked != null) _baked.Stop();
            _active = want;
            if (want == null) return;
            Debug.Log("[MusicBridge] Active backend: " + want.Name);

            if (want == _live)
                for (int i = 0; i < mappings.Count; i++)
                    if (mappings[i].direction != MapDirection.GameToMusic)
                        _live.ListenParameter(mappings[i].track, mappings[i].device, mappings[i].parameter);

            for (int i = 0; i < mappings.Count; i++) { mappings[i].lastSent = float.NaN; mappings[i].init = false; }
            if (_currentScene >= 0) want.FireScene(_currentScene, Quantize.None);
        }

        // ---- beats -----------------------------------------------------------------
        void RaiseBeat(int b)
        {
            _hasBeat = true;
            _lastBeatTime = Time.unscaledTime;
            if (_active != null) _beatLen = 60f / Mathf.Max(1f, _active.Tempo);
            if (Beat != null) Beat(b);
            onBeat.Invoke(b);
        }
        void RaiseBar(int b)
        {
            if (Bar != null) Bar(b);
            onBar.Invoke(b);
        }

        // ---- mappings --------------------------------------------------------------
        void PushMappings()
        {
            float dt = Time.unscaledDeltaTime;
            for (int i = 0; i < mappings.Count; i++)
            {
                ParamMapping m = mappings[i];
                if (m.direction == MapDirection.MusicToGame) continue;
                float g;
                if (!GameVars.TryGet(m.gameVariable, out g))
                {
                    if (!string.IsNullOrEmpty(m.gameVariable) && Time.unscaledTime - _startTime > 5f && _warnedVars.Add(m.gameVariable))
                        Debug.LogWarning("[MusicBridge] Mapping '" + m.name + "' reads game variable '" + m.gameVariable + "', which has never been set. Check the name against your GameVars.Set calls.");
                    continue;
                }
                if (m.direction == MapDirection.Both)
                {
                    if (Mathf.Approximately(g, m.lastFromMusic)) continue; // value just came from Live: don't echo it back
                    m.lastFromMusic = float.NaN;                            // game moved on: identical values later must push again
                }

                float t = Mathf.InverseLerp(m.gameMin, m.gameMax, g);
                if (m.curve != null && m.curve.length > 0) t = Mathf.Clamp01(m.curve.Evaluate(t));
                float target = Mathf.Lerp(m.musicMin, m.musicMax, t);

                if (!m.init) { m.current = target; m.init = true; }
                else m.current = Mathf.Lerp(m.current, target, 1f - Mathf.Pow(m.smoothing, dt * 60f));

                float eps = Mathf.Abs(m.musicMax - m.musicMin) * 0.002f;
                if (float.IsNaN(m.lastSent) || Mathf.Abs(m.current - m.lastSent) > eps)
                {
                    _active.SetParameter(m.track, m.device, m.parameter, m.current);
                    m.lastSent = m.current;
                    m.lastSendTime = Time.unscaledTime;
                }
            }
        }

        void HandleLiveParameter(int track, int device, int parameter, float value)
        {
            for (int i = 0; i < mappings.Count; i++)
            {
                ParamMapping m = mappings[i];
                if (m.direction == MapDirection.GameToMusic) continue;
                if (m.track != track || m.device != device || m.parameter != parameter) continue;
                if (m.direction == MapDirection.Both && Time.unscaledTime - m.lastSendTime < 0.25f) continue; // our own echo
                float t = Mathf.InverseLerp(m.musicMin, m.musicMax, value);
                float g = Mathf.Lerp(m.gameMin, m.gameMax, t);
                m.lastFromMusic = g;
                m.current = value; m.lastSent = value; m.init = true; // smoothing continues from Live's actual value
                GameVars.Set(m.gameVariable, g);
            }
        }

        // ---- triggers & scenes -----------------------------------------------------
        void RunTrigger(string eventName)
        {
            for (int i = 0; i < triggers.Count; i++)
            {
                EventTrigger t = triggers[i];
                if (t.eventName != eventName) continue;
                switch (t.action)
                {
                    case TriggerAction.FireScene: _currentScene = t.index; if (_active != null) _active.FireScene(t.index, t.quantize); break;
                    case TriggerAction.FireClip: if (_active != null) _active.FireClip(t.track, t.index, t.quantize); break;
                    case TriggerAction.StopTrack: if (_active != null) _active.StopTrack(t.track, t.quantize); break;
                    case TriggerAction.Play: if (_active != null) _active.Play(); break;
                    case TriggerAction.Stop: if (_active != null) _active.Stop(); break;
                    case TriggerAction.SetTempo: if (_active != null) _active.Tempo = t.value; break;
                }
            }
        }

        void OnSceneLoaded(Scene scene, LoadSceneMode loadMode) { ApplySceneMapping(scene.name); }

        void ApplySceneMapping(string unityScene)
        {
            for (int i = 0; i < sceneMappings.Count; i++)
            {
                SceneMapping s = sceneMappings[i];
                if (s.unityScene != unityScene) continue;
                if (s.musicScene >= 0)
                {
                    _currentScene = s.musicScene;
                    if (_active != null) _active.FireScene(s.musicScene, s.quantize);
                }
                else if (s.stopMusicIfNone && _active != null) _active.Stop();
                return;
            }
        }

        // ---- analysis --------------------------------------------------------------
        void HandleLiveRaw(OscMessage m)
        {
            if (m.Address == "/mb/analysis")
            {
                MusicAnalysis.Rms = m.F(0); MusicAnalysis.Low = m.F(1); MusicAnalysis.Mid = m.F(2); MusicAnalysis.High = m.F(3);
            }
            else if (m.Address == "/mb/onset") MusicAnalysis.RaiseOnset(m.F(0));
        }

        void UpdateAnalysis()
        {
            MusicAnalysis.Onset = Mathf.Max(0f, MusicAnalysis.Onset - Time.unscaledDeltaTime * 6f);
            if (_active != _baked || _baked == null) return;

            AudioListener.GetOutputData(_out, 0);
            float sum = 0f;
            for (int i = 0; i < _out.Length; i++) sum += _out[i] * _out[i];
            float rms = Mathf.Sqrt(sum / _out.Length);
            AudioListener.GetSpectrumData(_spec, 0, FFTWindow.BlackmanHarris);
            MusicAnalysis.Rms = Mathf.Clamp01(rms * 4f);
            MusicAnalysis.Low = Mathf.Clamp01(Avg(_spec, 0, 12) * 60f);
            MusicAnalysis.Mid = Mathf.Clamp01(Avg(_spec, 12, 96) * 120f);
            MusicAnalysis.High = Mathf.Clamp01(Avg(_spec, 96, 512) * 400f);
            if (rms > _prevRms * 1.5f + 0.02f) MusicAnalysis.RaiseOnset(Mathf.Clamp01((rms - _prevRms) * 8f));
            _prevRms = Mathf.Lerp(_prevRms, rms, 0.3f);
        }

        static float Avg(float[] a, int from, int to)
        {
            float s = 0f; for (int i = from; i < to; i++) s += a[i];
            return s / Mathf.Max(1, to - from);
        }

        // ---- manifest --------------------------------------------------------------
        [ContextMenu("Save Manifest To StreamingAssets")]
        public void SaveManifest()
        {
            var man = new MusicManifest
            {
                mappings = mappings, triggers = triggers, sceneMappings = sceneMappings,
                bakedTempo = bakedTempo, bakedBeatsPerBar = bakedBeatsPerBar, bakedLookaheadSeconds = bakedLookaheadSeconds
            };
            try
            {
                Directory.CreateDirectory(Application.streamingAssetsPath);
                File.WriteAllText(ManifestPath, JsonUtility.ToJson(man, true));
                Debug.Log("[MusicBridge] Manifest saved: " + ManifestPath);
            }
            catch (Exception e) { Debug.LogWarning("[MusicBridge] Manifest save failed: " + e.Message); }
        }

        [ContextMenu("Load Manifest From StreamingAssets")]
        public void LoadManifest()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            Debug.LogWarning("[MusicBridge] Manifest loading from StreamingAssets is not supported on Android (jar:// path).");
#else
            try
            {
                if (!File.Exists(ManifestPath)) return;
                var man = JsonUtility.FromJson<MusicManifest>(File.ReadAllText(ManifestPath));
                if (man == null) return;
                mappings = man.mappings; triggers = man.triggers; sceneMappings = man.sceneMappings;
                bakedTempo = man.bakedTempo; bakedBeatsPerBar = man.bakedBeatsPerBar; if (man.bakedLookaheadSeconds > 0f) bakedLookaheadSeconds = man.bakedLookaheadSeconds;
                Debug.Log("[MusicBridge] Manifest loaded.");
            }
            catch (Exception e) { Debug.LogWarning("[MusicBridge] Manifest load failed: " + e.Message); }
#endif
        }
    }

#if UNITY_EDITOR
    // ---------------------------------------------------------------------------------
    //  Editor window: Window > Music Bridge  (works in edit mode AND play mode)
    // ---------------------------------------------------------------------------------
    public class MusicBridgeWindow : EditorWindow
    {
        LiveBackend _ed;
        Vector2 _scroll;
        int _pt, _pd, _pp;
        float _pv;
        string _bakeFolder = "Assets/Audio/Baked";
        double _nextRepaint;

        [MenuItem("Window/Music Bridge")]
        static void Open() { GetWindow<MusicBridgeWindow>("Music Bridge"); }

        void OnEnable()
        {
            EditorApplication.update += Pump;
            EditorApplication.playModeStateChanged += OnPlayMode;
            AssemblyReloadEvents.beforeAssemblyReload += KillEd;
        }

        void OnDisable()
        {
            EditorApplication.update -= Pump;
            EditorApplication.playModeStateChanged -= OnPlayMode;
            AssemblyReloadEvents.beforeAssemblyReload -= KillEd;
            KillEd();
        }

        void OnPlayMode(PlayModeStateChange s) { if (s == PlayModeStateChange.ExitingEditMode) KillEd(); }

        static MusicBridge FindBridge()
        {
#if UNITY_2023_1_OR_NEWER
            return FindFirstObjectByType<MusicBridge>();
#else
            return FindObjectOfType<MusicBridge>();
#endif
        }
        void KillEd() { if (_ed != null) { _ed.Disconnect(); _ed = null; } }

        void Pump()
        {
            if (!Application.isPlaying && _ed != null) _ed.Tick();
            if (EditorApplication.timeSinceStartup > _nextRepaint) { _nextRepaint = EditorApplication.timeSinceStartup + 0.1; Repaint(); }
        }

        LiveBackend L { get { return Application.isPlaying ? MusicBridge.Live : _ed; } }
        IMusicBackend B { get { return Application.isPlaying ? MusicBridge.Backend : (IMusicBackend)_ed; } }

        void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            // ---- connection ----
            EditorGUILayout.LabelField("Connection", EditorStyles.boldLabel);
            if (Application.isPlaying)
            {
                var b = MusicBridge.Backend;
                EditorGUILayout.HelpBox(b == null ? "Play Mode: no active backend yet." : "Play Mode: active backend = " + b.Name + (b.IsPlaying ? " (playing)" : " (stopped)"), MessageType.Info);
            }
            else
            {
                EditorGUILayout.BeginHorizontal();
                if (_ed == null) { if (GUILayout.Button("Connect to Live")) { var cfg = FindBridge(); _ed = cfg != null ? new LiveBackend { Host = cfg.liveHost, SendPort = cfg.liveSendPort, ListenPort = cfg.liveListenPort, BindLoopbackOnly = cfg.bindLoopbackOnly } : new LiveBackend(); _ed.Connect(); } }
                else if (GUILayout.Button("Disconnect")) KillEd();
                EditorGUILayout.EndHorizontal();
                if (_ed != null)
                    EditorGUILayout.HelpBox(_ed.IsConnected ? "Connected to Live." : "Waiting for AbletonOSC on 127.0.0.1:11000 ..." + (string.IsNullOrEmpty(_ed.LastError) ? "" : "\n" + _ed.LastError), _ed.IsConnected ? MessageType.Info : MessageType.Warning);
            }

            var live = L;
            var back = B;
            bool ok = back != null && back.IsConnected;

            // ---- transport ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Transport", EditorStyles.boldLabel);
            EditorGUI.BeginDisabledGroup(!ok);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Play")) back.Play();
            if (GUILayout.Button("Stop")) back.Stop();
            EditorGUILayout.EndHorizontal();
            if (ok)
            {
                float t = EditorGUILayout.FloatField("Tempo", back.Tempo);
                if (!Mathf.Approximately(t, back.Tempo)) back.Tempo = t;
                EditorGUILayout.LabelField("Beat " + back.BeatIndex + "   Bar " + (back.BeatIndex / Mathf.Max(1, back.BeatsPerBar)));
            }
            EditorGUI.EndDisabledGroup();

            // ---- mirror ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Live Set Mirror", EditorStyles.boldLabel);
            if (live == null || !live.IsConnected) EditorGUILayout.LabelField("(connect to Live to mirror the set)");
            else
            {
                if (GUILayout.Button("Refresh Set")) live.RequestMirror();
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label("Scene", GUILayout.Width(60));
                for (int t = 0; t < live.TrackNames.Count; t++) GUILayout.Label(live.TrackNames[t], EditorStyles.boldLabel, GUILayout.Width(90));
                EditorGUILayout.EndHorizontal();
                for (int s = 0; s < live.SceneCount; s++)
                {
                    EditorGUILayout.BeginHorizontal();
                    if (GUILayout.Button("▶ " + s, GUILayout.Width(60))) live.FireScene(s, Quantize.Bar);
                    for (int t = 0; t < live.TrackNames.Count; t++)
                    {
                        string[] names;
                        string label = "";
                        if (live.ClipNames.TryGetValue(t, out names) && s < names.Length) label = names[s];
                        EditorGUI.BeginDisabledGroup(string.IsNullOrEmpty(label));
                        if (GUILayout.Button(string.IsNullOrEmpty(label) ? "·" : label, GUILayout.Width(90))) live.FireClip(t, s, Quantize.Bar);
                        EditorGUI.EndDisabledGroup();
                    }
                    EditorGUILayout.EndHorizontal();
                }
            }

            // ---- parameter probe / mapping authoring ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Parameter Probe & Mapping", EditorStyles.boldLabel);
            _pt = EditorGUILayout.IntField("Track", _pt);
            _pd = EditorGUILayout.IntField("Device", _pd);
            _pp = EditorGUILayout.IntField("Parameter", _pp);
            EditorGUI.BeginDisabledGroup(!ok);
            EditorGUI.BeginChangeCheck();
            _pv = EditorGUILayout.Slider("Value", _pv, 0f, 1f);
            if (EditorGUI.EndChangeCheck()) back.SetParameter(_pt, _pd, _pp, _pv);
            EditorGUI.EndDisabledGroup();

            var bridge = FindBridge();
            EditorGUI.BeginDisabledGroup(bridge == null);
            if (GUILayout.Button("Add Mapping To Scene's MusicBridge"))
            {
                Undo.RecordObject(bridge, "Add music mapping");
                bridge.mappings.Add(new ParamMapping { name = "T" + _pt + " D" + _pd + " P" + _pp, gameVariable = "myVariable", track = _pt, device = _pd, parameter = _pp });
                EditorUtility.SetDirty(bridge);
            }
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Save Manifest JSON")) bridge.SaveManifest();
            if (GUILayout.Button("Load Manifest JSON")) { Undo.RecordObject(bridge, "Load manifest"); bridge.LoadManifest(); EditorUtility.SetDirty(bridge); }
            EditorGUILayout.EndHorizontal();

            // ---- baked set builder ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Baked Set Builder (for shipping)", EditorStyles.boldLabel);
            _bakeFolder = EditorGUILayout.TextField("Stem Folder", _bakeFolder);
            EditorGUILayout.HelpBox("Export per-track loops from Live (File > Export Audio/Video), name them S{scene}_T{track}_{name}.wav, put them in the folder, then build.", MessageType.None);
            if (GUILayout.Button("Build Baked Set From Folder")) BuildBaked(bridge);
            EditorGUI.EndDisabledGroup();

            EditorGUILayout.EndScrollView();
        }

        void BuildBaked(MusicBridge bridge)
        {
            if (bridge == null) return;
            if (!AssetDatabase.IsValidFolder(_bakeFolder)) { EditorUtility.DisplayDialog("Music Bridge", "Folder not found: " + _bakeFolder, "OK"); return; }
            var rx = new Regex(@"^S(\d+)_T(\d+)_?(.*)$", RegexOptions.IgnoreCase);
            var scenes = new SortedDictionary<int, BakedScene>();
            foreach (string guid in AssetDatabase.FindAssets("t:AudioClip", new[] { _bakeFolder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                Match m = rx.Match(Path.GetFileNameWithoutExtension(path));
                if (!m.Success) continue;
                int s = int.Parse(m.Groups[1].Value), t = int.Parse(m.Groups[2].Value);
                BakedScene bs;
                if (!scenes.TryGetValue(s, out bs)) { bs = new BakedScene { scene = s, name = "Scene " + s }; scenes[s] = bs; }
                bs.stems.Add(new BakedStem { track = t, name = m.Groups[3].Value, clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path) });
            }
            Undo.RecordObject(bridge, "Build baked set");
            bridge.bakedScenes = new List<BakedScene>(scenes.Values);
            EditorUtility.SetDirty(bridge);
            Debug.Log("[MusicBridge] Baked set built: " + scenes.Count + " scenes.");
        }
    }
#endif
}
