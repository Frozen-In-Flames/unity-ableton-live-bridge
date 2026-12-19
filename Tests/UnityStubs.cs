// Faithful minimal Unity API stubs for headless compile and logic tests.
// These stand in for UnityEngine / UnityEditor surface area only. They do not
// emulate Unity audio rendering, scene serialization, or the editor GUI.
using System;
using System.Collections.Generic;

namespace UnityEngine
{
    public class Object
    {
        public string name;
        public static void Destroy(Object o) { }
        public static T FindObjectOfType<T>() where T : Object { return null; }
        public static T FindFirstObjectByType<T>() where T : Object { return null; }
        public static void DontDestroyOnLoad(Object o) { }
    }

    public class Component : Object
    {
        public GameObject gameObject { get; internal set; }
        public Transform transform { get { return gameObject != null ? gameObject.transform : null; } }
        public T GetComponent<T>() where T : Component { return gameObject != null ? gameObject.GetComponent<T>() : null; }
    }

    public class Behaviour : Component { public bool enabled = true; }
    public class MonoBehaviour : Behaviour { }

    public class Transform : Component
    {
        public Transform parent { get; private set; }
        public void SetParent(Transform p, bool worldPositionStays) { parent = p; }
    }

    public class GameObject : Object
    {
        readonly List<Component> _components = new List<Component>();
        public Transform transform { get; private set; }
        public GameObject(string name)
        {
            this.name = name;
            transform = new Transform { gameObject = this };
            _components.Add(transform);
        }
        public T AddComponent<T>() where T : Component, new()
        {
            var c = new T { gameObject = this };
            _components.Add(c);
            return c;
        }
        public T GetComponent<T>() where T : Component
        {
            foreach (var c in _components) if (c is T) return (T)c;
            return null;
        }
    }

    public class AudioClip : Object { public float length; }

    public class AudioSource : Behaviour
    {
        public bool playOnAwake, loop, isPlaying;
        public float spatialBlend, volume = 1f, pitch = 1f;
        public AudioClip clip;
        public double scheduledStart = -1, scheduledEnd = -1;
        public int playScheduledCount, stopCount;
        public void PlayScheduled(double t) { scheduledStart = t; isPlaying = true; playScheduledCount++; }
        public void SetScheduledEndTime(double t) { scheduledEnd = t; }
        public void Stop() { isPlaying = false; stopCount++; }
    }

    public class AudioLowPassFilter : Behaviour { public float cutoffFrequency = 22000f; }

    public static class AudioSettings { public static double dspTime; }

    public enum FFTWindow { BlackmanHarris }
    public static class AudioListener
    {
        public static void GetOutputData(float[] data, int channel) { Array.Clear(data, 0, data.Length); }
        public static void GetSpectrumData(float[] data, int channel, FFTWindow window) { Array.Clear(data, 0, data.Length); }
    }

    public static class Mathf
    {
        public static float Max(float a, float b) { return Math.Max(a, b); }
        public static int Max(int a, int b) { return Math.Max(a, b); }
        public static float Clamp(float v, float a, float b) { return Math.Max(a, Math.Min(b, v)); }
        public static float Clamp01(float v) { return Clamp(v, 0f, 1f); }
        public static float Lerp(float a, float b, float t) { return a + (b - a) * Clamp01(t); }
        public static float InverseLerp(float a, float b, float v)
        {
            if (Math.Abs(b - a) < 1e-9f) return 0f;
            return Clamp01((v - a) / (b - a));
        }
        public static float Pow(float f, float p) { return (float)Math.Pow(f, p); }
        public static float Abs(float f) { return Math.Abs(f); }
        public static float Sqrt(float f) { return (float)Math.Sqrt(f); }
        public static int RoundToInt(float f) { return (int)Math.Round(f); }
        public static bool Approximately(float a, float b) { return Math.Abs(a - b) < 1e-6f; }
    }

    public struct Vector2 { public float x, y; }

    public class AnimationCurve
    {
        public int length { get { return 2; } }
        public static AnimationCurve Linear(float t0, float v0, float t1, float v1) { return new AnimationCurve(); }
        public float Evaluate(float t) { return Mathf.Clamp01(t); }
    }

    public static class Debug
    {
        public static readonly List<string> Logs = new List<string>();
        public static readonly List<string> Warnings = new List<string>();
        public static void Log(object m) { Logs.Add(m != null ? m.ToString() : ""); }
        public static void LogWarning(object m) { Warnings.Add(m != null ? m.ToString() : ""); }
    }

    public static class Time
    {
        public static float unscaledTime;
        public static float unscaledDeltaTime = 0.016f;
    }

    public static class Application
    {
        public static bool isPlaying;
        public static string streamingAssetsPath = "/tmp";
    }

    public static class JsonUtility
    {
        public static string ToJson(object o, bool pretty) { return "{}"; }
        public static T FromJson<T>(string json) where T : class { return null; }
    }

    [AttributeUsage(AttributeTargets.Field)] public class HeaderAttribute : Attribute { public HeaderAttribute(string h) { } }
    [AttributeUsage(AttributeTargets.Field)] public class TooltipAttribute : Attribute { public TooltipAttribute(string t) { } }
    [AttributeUsage(AttributeTargets.Field)] public class RangeAttribute : Attribute { public RangeAttribute(float a, float b) { } }
    [AttributeUsage(AttributeTargets.Class)] public class AddComponentMenu : Attribute { public AddComponentMenu(string m) { } }
    [AttributeUsage(AttributeTargets.Class)] public class DefaultExecutionOrder : Attribute { public DefaultExecutionOrder(int o) { } }
    [AttributeUsage(AttributeTargets.Method)] public class ContextMenu : Attribute { public ContextMenu(string m) { } }
    [AttributeUsage(AttributeTargets.Method)] public class RuntimeInitializeOnLoadMethodAttribute : Attribute
    { public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType t) { } }
    public enum RuntimeInitializeLoadType { SubsystemRegistration, AfterSceneLoad, BeforeSceneLoad }

    namespace Events
    {
        [Serializable]
        public class UnityEvent<T>
        {
            readonly List<Action<T>> _listeners = new List<Action<T>>();
            public void AddListener(Action<T> a) { _listeners.Add(a); }
            public void Invoke(T v) { foreach (var l in _listeners.ToArray()) l(v); }
        }
    }

    namespace SceneManagement
    {
        public struct Scene { public string name; }
        public enum LoadSceneMode { Single, Additive }
        public delegate void SceneLoadedCallback(Scene scene, LoadSceneMode mode);
        public static class SceneManager
        {
            public static event SceneLoadedCallback sceneLoaded;
            public static Scene GetActiveScene() { return new Scene { name = "StubScene" }; }
            public static void RaiseLoaded(string name)
            {
                if (sceneLoaded != null) sceneLoaded(new Scene { name = name }, LoadSceneMode.Single);
            }
        }
    }
}

#if UNITY_EDITOR
namespace UnityEditor
{
    using UnityEngine;
    public enum MessageType { None, Info, Warning, Error }
    public enum PlayModeStateChange { EnteredEditMode, ExitingEditMode, EnteredPlayMode, ExitingPlayMode }

    public class EditorWindow : ScriptableObjectStub
    {
        public void Repaint() { }
        public static T GetWindow<T>(string title) where T : EditorWindow, new() { return new T(); }
    }
    public class ScriptableObjectStub : Object { }

    [AttributeUsage(AttributeTargets.Method)] public class MenuItem : Attribute { public MenuItem(string m) { } }

    public class GUIStyle { }
    public class GUILayoutOption { }
    public static class EditorStyles { public static GUIStyle boldLabel = new GUIStyle(); }

    public static class GUILayout
    {
        public static GUILayoutOption Width(float w) { return new GUILayoutOption(); }
        public static bool Button(string text, params GUILayoutOption[] o) { return false; }
        public static void Label(string text, params GUILayoutOption[] o) { }
        public static void Label(string text, GUIStyle s, params GUILayoutOption[] o) { }
    }

    public static class EditorGUILayout
    {
        public static Vector2 BeginScrollView(Vector2 v) { return v; }
        public static void EndScrollView() { }
        public static void LabelField(string t) { }
        public static void LabelField(string t, GUIStyle s) { }
        public static void HelpBox(string t, MessageType m) { }
        public static void BeginHorizontal() { }
        public static void EndHorizontal() { }
        public static void Space() { }
        public static float FloatField(string t, float v) { return v; }
        public static int IntField(string t, int v) { return v; }
        public static float Slider(string t, float v, float a, float b) { return v; }
        public static string TextField(string t, string v) { return v; }
    }

    public static class EditorGUI
    {
        public static void BeginDisabledGroup(bool d) { }
        public static void EndDisabledGroup() { }
        public static void BeginChangeCheck() { }
        public static bool EndChangeCheck() { return false; }
    }

    public static class EditorApplication
    {
        public static event Action update;
        public static event Action<PlayModeStateChange> playModeStateChanged;
        public static double timeSinceStartup;
        public static void RaiseUpdate() { if (update != null) update(); }
    }

    public static class AssemblyReloadEvents { public static event Action beforeAssemblyReload; }

    public static class Undo { public static void RecordObject(Object o, string name) { } }
    public static class EditorUtility
    {
        public static void SetDirty(Object o) { }
        public static bool DisplayDialog(string t, string m, string ok) { return true; }
    }
    public static class AssetDatabase
    {
        public static bool IsValidFolder(string p) { return false; }
        public static string[] FindAssets(string filter, string[] folders) { return new string[0]; }
        public static string GUIDToAssetPath(string guid) { return ""; }
        public static T LoadAssetAtPath<T>(string path) where T : Object { return null; }
    }
}
#endif
