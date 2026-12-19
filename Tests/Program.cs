using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using MusicBridgeKit;
using UnityEngine;

static class T
{
    public static int Passed, Failed;
    public static void Check(string name, bool cond, string detail = "")
    {
        if (cond) { Passed++; Console.WriteLine("PASS " + name); }
        else { Failed++; Console.WriteLine("FAIL " + name + " " + detail); }
    }
    public static void Eq(string name, object a, object b)
    { Check(name, Equals(a, b), "expected " + b + " got " + a); }
}

class Program
{
    static List<OscMessage> Parse(byte[] b)
    {
        var list = new List<OscMessage>();
        Osc.Parse(b, b.Length, list);
        return list;
    }

    static object GetField(object o, string name)
    {
        return o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(o);
    }
    static void Call(object o, string name)
    {
        o.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(o, null);
    }

    static void OscTests()
    {
        var enc = Osc.Encode("/live/song/set/tempo", 123.5f);
        var msgs = Parse(enc);
        T.Eq("osc roundtrip count", msgs.Count, 1);
        T.Eq("osc roundtrip address", msgs[0].Address, "/live/song/set/tempo");
        T.Check("osc roundtrip float", Math.Abs(msgs[0].F(0) - 123.5f) < 0.001f);

        var enc2 = Osc.Encode("/live/device/set/parameter/value", 1, 0, 2, 0.75f);
        var m2 = Parse(enc2)[0];
        T.Check("osc mixed args", m2.I(0) == 1 && m2.I(1) == 0 && m2.I(2) == 2 && Math.Abs(m2.F(3) - 0.75f) < 0.001f);

        var enc3 = Osc.Encode("/x", "hello", true, false, 5000000000L);
        var m3 = Parse(enc3)[0];
        T.Check("osc string/bool/int64", m3.S(0) == "hello" && (bool)m3.Args[1] && !(bool)m3.Args[2] && (long)m3.Args[3] == 5000000000L);

        // Handoff verification packet: truncated float arg must be dropped silently.
        var trunc = new List<byte>();
        trunc.AddRange(Encoding.ASCII.GetBytes("/live/song/get/tempo"));
        trunc.AddRange(new byte[] { 0, 0, 0, 0 });
        trunc.AddRange(Encoding.ASCII.GetBytes(",f"));
        T.Eq("osc truncated packet dropped", Parse(trunc.ToArray()).Count, 0);

        // Unterminated address, unknown type tag, empty packet, garbage.
        T.Eq("osc unterminated dropped", Parse(Encoding.ASCII.GetBytes("/live/song/get/tempo")).Count, 0);
        var bad = new List<byte>();
        bad.AddRange(Encoding.ASCII.GetBytes("/x")); bad.AddRange(new byte[] { 0, 0 });
        bad.AddRange(Encoding.ASCII.GetBytes(",z")); bad.AddRange(new byte[] { 0, 0 });
        bad.AddRange(new byte[] { 0, 0, 0, 1 });
        T.Eq("osc unknown tag dropped", Parse(bad.ToArray()).Count, 0);
        T.Eq("osc empty dropped", Parse(new byte[0]).Count, 0);
        T.Eq("osc garbage dropped", Parse(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }).Count, 0);

        // Bundle of two messages.
        var inner1 = Osc.Encode("/live/song/get/beat", 7);
        var inner2 = Osc.Encode("/live/song/get/tempo", 98f);
        var bundle = new List<byte>();
        bundle.AddRange(Encoding.ASCII.GetBytes("#bundle")); bundle.Add(0);
        bundle.AddRange(new byte[8]); // timetag
        foreach (var inner in new[] { inner1, inner2 })
        {
            bundle.Add((byte)(inner.Length >> 24)); bundle.Add((byte)(inner.Length >> 16));
            bundle.Add((byte)(inner.Length >> 8)); bundle.Add((byte)inner.Length);
            bundle.AddRange(inner);
        }
        var bm = Parse(bundle.ToArray());
        T.Check("osc bundle", bm.Count == 2 && bm[0].I(0) == 7 && Math.Abs(bm[1].F(0) - 98f) < 0.001f);

        // Negative / out-of-range arg access is safe.
        T.Check("osc arg guards", bm[0].F(-1) == 0f && bm[0].S(99) == "");
    }

    static void QuantizeAndVarsTests()
    {
        T.Eq("quantize beats bar", QuantizeUtil.Beats(Quantize.Bar, 4), 4);
        T.Eq("quantize beats two bars 3/4", QuantizeUtil.Beats(Quantize.TwoBars, 3), 6);
        T.Eq("quantize beats none", QuantizeUtil.Beats(Quantize.None, 4), 0);
        // Live clip_trigger_quantization enum: 0 none, 2 = 4 bars, 3 = 2 bars, 4 = 1 bar, 7 = 1/4.
        T.Eq("live quantize none", QuantizeUtil.ToLive(Quantize.None), 0);
        T.Eq("live quantize beat", QuantizeUtil.ToLive(Quantize.Beat), 7);
        T.Eq("live quantize bar", QuantizeUtil.ToLive(Quantize.Bar), 4);
        T.Eq("live quantize two bars", QuantizeUtil.ToLive(Quantize.TwoBars), 3);
        T.Eq("live quantize four bars", QuantizeUtil.ToLive(Quantize.FourBars), 2);

        GameVars.Set("health", 0.4f);
        T.Check("gamevars get", Math.Abs(GameVars.Get("health") - 0.4f) < 0.001f);
        float v; T.Check("gamevars tryget miss", !GameVars.TryGet("nope", out v));

        // Static reset hook clears vars, analysis, subscribers.
        int beats = 0;
        MusicBridge.Beat += b => beats++;
        MusicAnalysis.Rms = 0.9f;
        typeof(MusicBridge).GetMethod("ResetStatics", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
        T.Check("reset clears gamevars", !GameVars.TryGet("health", out v));
        T.Check("reset clears analysis", MusicAnalysis.Rms == 0f);
        T.Check("reset clears instance", MusicBridge.Instance == null);
    }

    // Live backend protocol test. UDP sends are blocked in some sandboxes, so this
    // drives the backend exactly as AbletonOSC would: outbound addresses are captured
    // through OscLink.OnSend, inbound replies are injected into the inbox queue in
    // the shapes verified against the AbletonOSC source (track/device ids prepended,
    // empty clip slots as null, is_playing as bool).
    static void LiveTests()
    {
        var live = new LiveBackend { Host = "localhost", SendPort = 11000, ListenPort = 11001 };
        var sent = new List<KeyValuePair<string, object[]>>();
        int beatSeen = -1, barSeen = -1;
        float paramSeen = -1f;
        live.OnBeat += b => beatSeen = b;
        live.OnBar += b => barSeen = b;
        live.OnParameter += (t, d, p, v) => paramSeen = v;
        live.Connect();
        var link = (OscLink)GetField(live, "_link");
        T.Check("live link opened", link != null, live.LastError ?? "");
        if (link == null) return;
        link.OnSend += (addr, args) => sent.Add(new KeyValuePair<string, object[]>(addr, args));

        void Inject(string addr, params object[] args)
        {
            link.Inbox.Enqueue(new OscMessage { Address = addr, Args = args });
            live.Tick();
        }
        bool Saw(string addr) { foreach (var kv in sent) if (kv.Key == addr) return true; return false; }
        object[] Find(string addr) { foreach (var kv in sent) if (kv.Key == addr) return kv.Value; return null; }

        // Analysis traffic alone must not fake a Live connection.
        Inject("/mb/analysis", 0.5f, 0.1f, 0.2f, 0.3f);
        T.Check("analysis packet does not fake connection", !live.IsConnected);

        Inject("/live/song/get/tempo", 128f);
        T.Check("live connects on tempo reply", live.IsConnected);
        T.Check("live tempo mirrored", Math.Abs(live.Tempo - 128f) < 0.001f, live.Tempo.ToString());

        // The protocol fix: listener addresses must use start_listen, never start_listening.
        T.Check("live sends start_listen/beat", Saw("/live/song/start_listen/beat"));
        T.Check("live sends start_listen/is_playing", Saw("/live/song/start_listen/is_playing"));
        T.Check("live sends start_listen/tempo", Saw("/live/song/start_listen/tempo"));
        bool badAddr = false;
        foreach (var kv in sent) if (kv.Key.Contains("listening")) badAddr = true;
        T.Check("live never sends start_listening", !badAddr);
        T.Check("live requests mirror on connect", Saw("/live/song/get/track_names") && Saw("/live/song/get/num_scenes"));

        Inject("/live/song/get/is_playing", true);
        Inject("/live/song/get/signature_numerator", 3);
        Inject("/live/song/get/track_names", "Drums", "Bass");
        Inject("/live/song/get/num_scenes", 2);
        Inject("/live/track/get/clips/name", 0, "Intro", null);
        Inject("/live/track/get/clips/name", 1, "Verse", "Chorus");
        T.Check("live is_playing mirrored", live.IsPlaying);
        T.Eq("live beats per bar mirrored", live.BeatsPerBar, 3);
        T.Check("live track names mirrored", live.TrackNames.Count == 2 && live.TrackNames[0] == "Drums");
        T.Eq("live scene count mirrored", live.SceneCount, 2);
        T.Check("live clip names mirrored", live.ClipNames[0][0] == "Intro" && live.ClipNames[0][1] == "" && live.ClipNames[1][1] == "Chorus");
        T.Check("live requests clips per track", Saw("/live/track/get/clips/name"));

        // Beat event inbound (3/4: beat 6 is bar 2).
        Inject("/live/song/get/beat", 6);
        T.Eq("live beat event", beatSeen, 6);
        T.Eq("live bar event", barSeen, 2);

        // Parameter listener subscription is idempotent; value replies carry ids.
        live.ListenParameter(0, 1, 2);
        live.ListenParameter(0, 1, 2);
        int listenCount = 0;
        foreach (var kv in sent) if (kv.Key == "/live/device/start_listen/parameter/value") listenCount++;
        T.Eq("live parameter listen sent once", listenCount, 1);
        Inject("/live/device/get/parameter/value", 0, 1, 2, 0.42f);
        T.Check("live parameter value delivered", Math.Abs(paramSeen - 0.42f) < 0.001f, paramSeen.ToString());

        // Quantized launch sets global quantization then fires.
        live.FireScene(1, Quantize.Bar);
        var q = Find("/live/song/set/clip_trigger_quantization");
        T.Check("live fire sets quantization 4 (1 bar)", q != null && (int)q[0] == 4);
        var fs = Find("/live/scene/fire");
        T.Check("live scene fire sent", fs != null && (int)fs[0] == 1);
        live.FireClip(1, 0, Quantize.Beat);
        var fc = Find("/live/clip/fire");
        T.Check("live clip fire sent", fc != null && (int)fc[0] == 1 && (int)fc[1] == 0);
        live.StopTrack(1, Quantize.None);
        T.Check("live stop track sent", Saw("/live/track/stop_all_clips"));
        live.Play(); live.Stop();
        T.Check("live transport sent", Saw("/live/song/start_playing") && Saw("/live/song/stop_playing"));
        live.SetParameter(0, 0, 1, 0.5f);
        var sp = Find("/live/device/set/parameter/value");
        T.Check("live set parameter sent", sp != null && (int)sp[2] == 1 && Math.Abs((float)sp[3] - 0.5f) < 0.001f);
        live.Tempo = 140f;
        var st = Find("/live/song/set/tempo");
        T.Check("live set tempo sent", st != null && Math.Abs((float)st[0] - 140f) < 0.001f);

        live.Disconnect();
        T.Check("live disconnect sends stop_listen", Saw("/live/song/stop_listen/beat"));
        T.Check("live disconnect stops parameter listen", Saw("/live/device/stop_listen/parameter/value"));
        T.Check("live disconnected state", !live.IsConnected);
    }

    static BakedBackend MakeBaked(out AudioClip clipA, out AudioClip clipB)
    {
        clipA = new AudioClip { name = "A", length = 2f };
        clipB = new AudioClip { name = "B", length = 2f };
        var scenes = new List<BakedScene>
        {
            new BakedScene { scene = 0, name = "S0", stems = new List<BakedStem> { new BakedStem { track = 0, name = "A", clip = clipA } } },
            new BakedScene { scene = 1, name = "S1", stems = new List<BakedStem> { new BakedStem { track = 0, name = "B", clip = clipB } } },
        };
        var root = new GameObject("root");
        return new BakedBackend(root.transform, scenes, 120f, 4);
    }

    static object VoiceOf(BakedBackend b, int track)
    {
        var voices = (IDictionary)GetField(b, "_voices");
        return voices[track];
    }
    static AudioSource CurSource(object voice)
    {
        return (AudioSource)voice.GetType().GetField("cur").GetValue(voice);
    }

    static void BakedTests()
    {
        AudioClip a, b;
        var baked = MakeBaked(out a, out b);
        AudioSettings.dspTime = 0;
        baked.Play(); // grid origin t0 = 0.1, bar = 2s
        baked.FireScene(0, Quantize.None);
        var v = VoiceOf(baked, 0);
        T.Check("baked immediate scene scheduled", CurSource(v) != null && CurSource(v).clip == a);

        // Two bar-quantized launches before the bar line: only the second plays.
        AudioSettings.dspTime = 0.2;
        baked.FireScene(1, Quantize.Bar);
        baked.FireScene(0, Quantize.Bar);
        AudioSettings.dspTime = 2.05;
        baked.Tick();
        T.Check("baked second launch wins", CurSource(v).clip == a);
        T.Check("baked launch on bar boundary", Math.Abs(CurSource(v).scheduledStart - 2.1) < 0.001,
            CurSource(v).scheduledStart.ToString());

        // Beat events advance on the grid.
        int lastBeat = -1, lastBar = -1;
        baked.OnBeat += x => lastBeat = x;
        baked.OnBar += x => lastBar = x;
        AudioSettings.dspTime = 4.2;
        baked.Tick();
        T.Check("baked beats advance", lastBeat >= 8, lastBeat.ToString());
        T.Check("baked bars advance", lastBar >= 2, lastBar.ToString());

        // Stop cancels pending launches.
        baked.FireScene(1, Quantize.Bar);
        baked.Stop();
        int scheduledBefore = 0;
        var va = (AudioSource)v.GetType().GetField("a").GetValue(v);
        var vb = (AudioSource)v.GetType().GetField("b").GetValue(v);
        scheduledBefore = va.playScheduledCount + vb.playScheduledCount;
        AudioSettings.dspTime = 10;
        baked.Tick();
        T.Check("baked stop cancels pending", va.playScheduledCount + vb.playScheduledCount == scheduledBefore);
        T.Check("baked stop state", !baked.IsPlaying);

        // Parameter convention: 0 volume, 1 cutoff Hz, 2 pitch.
        baked.SetParameter(0, 0, 0, 0.25f);
        baked.SetParameter(0, 0, 1, 800f);
        baked.SetParameter(0, 0, 2, 1.5f);
        T.Check("baked params applied", Math.Abs(va.volume - 0.25f) < 0.001f &&
            Math.Abs(((AudioLowPassFilter)v.GetType().GetField("fa").GetValue(v)).cutoffFrequency - 800f) < 0.001f &&
            Math.Abs(va.pitch - 1.5f) < 0.001f);
        baked.SetParameter(0, 0, 1, 999999f);
        T.Check("baked cutoff clamped", ((AudioLowPassFilter)v.GetType().GetField("fa").GetValue(v)).cutoffFrequency == 22000f);
        T.Check("baked tempo fixed", baked.Tempo == 120f);
        baked.Tempo = 90f;
        T.Check("baked tempo setter is no-op", baked.Tempo == 120f);
    }

    static void ComponentTests()
    {
        // BakedOnly component: mapping pushes scaled raw values, scene mapping fires.
        typeof(MusicBridge).GetMethod("ResetStatics", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
        var go = new GameObject("Bridge");
        var bridge = go.AddComponent<MusicBridge>();
        bridge.mode = BackendMode.BakedOnly;
        bridge.bakedTempo = 120f;
        var clip = new AudioClip { name = "A", length = 2f };
        bridge.bakedScenes = new List<BakedScene>
        {
            new BakedScene { scene = 0, stems = new List<BakedStem> { new BakedStem { track = 0, clip = clip } } }
        };
        bridge.mappings = new List<ParamMapping>
        {
            new ParamMapping { name = "filter", gameVariable = "health", track = 0, device = 0, parameter = 1,
                gameMin = 0f, gameMax = 1f, musicMin = 100f, musicMax = 10100f, smoothing = 0f }
        };
        bridge.triggers = new List<EventTrigger>
        {
            new EventTrigger { eventName = "boss", action = TriggerAction.FireScene, index = 0, quantize = Quantize.None }
        };
        AudioSettings.dspTime = 100;
        Time.unscaledTime = 0f;
        Call(bridge, "Awake");
        Call(bridge, "Start");
        T.Check("component backend is baked", MusicBridge.Backend != null && MusicBridge.Backend.Name == "Baked");

        GameVars.Set("health", 0.5f);
        Time.unscaledTime = 0.1f;
        Call(bridge, "Update");
        var baked = (BakedBackend)GetField(bridge, "_baked");
        var voice = VoiceOf(baked, 0);
        float cut = (float)voice.GetType().GetField("cut").GetValue(voice);
        T.Check("mapping scales to raw music range", Math.Abs(cut - 5100f) < 1f, cut.ToString());

        MusicBridge.Trigger("boss");
        T.Check("trigger fires scene", CurSource(voice) != null && CurSource(voice).clip == clip);

        int beatCount = 0;
        MusicBridge.Beat += x => beatCount++;
        AudioSettings.dspTime = 103;
        Call(bridge, "Update");
        T.Check("component beat events flow", beatCount > 0, beatCount.ToString());
        T.Check("beat phase in range", MusicBridge.BeatPhase >= 0f && MusicBridge.BeatPhase <= 1f);
        Call(bridge, "OnDestroy");
    }

    static int Main()
    {
        OscTests();
        QuantizeAndVarsTests();
        LiveTests();
        BakedTests();
        ComponentTests();
        Console.WriteLine("RESULT passed=" + T.Passed + " failed=" + T.Failed);
        return T.Failed == 0 ? 0 : 1;
    }
}
