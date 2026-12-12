using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Media;
using GameReaderCommon;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace DD2Haptics
{
    public class ChannelSettings
    {
        public string Name = "";
        public bool Dealt = true;   // your hits (and "other" hits)
        public bool Taken = true;   // hits on you
        public double Gain = 100;   // 0..100 %
    }

    public class DeviceSettings
    {
        public string DeviceId = "";
        public string Name = "";
        public bool Enabled = true;
        public List<ChannelSettings> Channels = new List<ChannelSettings>();
    }

    public class Settings
    {
        public string HitFile = @"D:\Games\Dragons Dogma 2\reframework\data\dd2_simhub\hit.txt";
        public bool Enabled = true;
        public double Volume = 0.8;
        public double DealtFrequency = 45;
        public double TakenFrequency = 30;
        public double OtherFrequency = 55;
        public double DurationMs = 140;
        public bool ImportedFromShakeIt = false;
        public List<DeviceSettings> Devices = new List<DeviceSettings>();
    }

    [PluginDescription("Pulses bass shakers when your sword hits in Dragon's Dogma 2 (needs the REFramework script dd2_simhub_haptics.lua)")]
    [PluginAuthor("DD2Haptics")]
    [PluginName("DD2 Haptics")]
    public class DD2HapticsPlugin : IPlugin, IDataPlugin, IWPFSettingsV2
    {
        public PluginManager PluginManager { get; set; }
        public ImageSource PictureIcon => null;
        public string LeftMenuTitle => "DD2 Haptics";

        public Settings Settings { get; private set; } = new Settings();
        public string Status { get; private set; } = "Starting";
        public int HitCountForUi => _hitCount;
        public string LastHitForUi => _lastHitUtc == DateTime.MinValue ? "none" : $"{_lastKind} at {_lastHitUtc.ToLocalTime():HH:mm:ss}";

        static string SimHubDir => AppDomain.CurrentDomain.BaseDirectory;
        static string SettingsPath => Path.Combine(SimHubDir, "PluginsData", "DD2Haptics.json");
        static string ShakeItPath => Path.Combine(SimHubDir, "PluginsData", "Common", "ShakeITBassShakersSettingsV2.json");

        readonly object _audioLock = new object();
        readonly List<Output> _outputs = new List<Output>();
        Thread _watcher;
        volatile bool _running;
        long _lastSeq = -1;
        int _hitCount;
        string _lastKind = "";
        double _lastIntensity;
        DateTime _lastHitUtc = DateTime.MinValue;
        DateTime _lastFileWriteUtc = DateTime.MinValue;

        class Output
        {
            public DeviceSettings Cfg;
            public WasapiOut Out;
            public MixingSampleProvider Mixer;
            public int Channels;
        }

        public void Init(PluginManager pluginManager)
        {
            LoadSettings();
            bool noRouting = !Settings.Devices.Any(d => d.Channels.Any(c => c.Dealt || c.Taken));
            if ((!Settings.ImportedFromShakeIt && Settings.Devices.Count == 0) || noRouting)
            {
                // first run, or every channel is switched off (nothing could ever play): take ShakeIt's setup
                bool ok = ImportFromShakeIt(out var msg);
                Log(msg);
                if (!ok && noRouting)
                    foreach (var ch in Settings.Devices.SelectMany(d => d.Channels)) { ch.Dealt = true; ch.Taken = true; }
                Settings.ImportedFromShakeIt = true;
                SaveSettings();
            }
            pluginManager.AddProperty("Pulse", GetType(), 0.0, "0-100, decays after each hit");
            pluginManager.AddProperty("HitCount", GetType(), 0, "Hits received from game");
            pluginManager.AddProperty("LastKind", GetType(), "", "dealt / taken / other");
            pluginManager.AddProperty("GameLinkActive", GetType(), false, "Hit file updated in the last 10 minutes");
            StartAudio();
            _running = true;
            _watcher = new Thread(WatchLoop) { IsBackground = true, Name = "DD2Haptics watcher" };
            _watcher.Start();
        }

        public void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            double ms = (DateTime.UtcNow - _lastHitUtc).TotalMilliseconds;
            double pulse = ms < Settings.DurationMs ? 100.0 * _lastIntensity * (1 - ms / Settings.DurationMs) : 0;
            pluginManager.SetPropertyValue("Pulse", GetType(), pulse);
            pluginManager.SetPropertyValue("HitCount", GetType(), _hitCount);
            pluginManager.SetPropertyValue("LastKind", GetType(), _lastKind);
            pluginManager.SetPropertyValue("GameLinkActive", GetType(), (DateTime.UtcNow - _lastFileWriteUtc).TotalMinutes < 10);
        }

        public void End(PluginManager pluginManager)
        {
            _running = false;
            SaveSettings();
            StopAudio();
        }

        public Control GetWPFSettingsControl(PluginManager pluginManager) => new SettingsControl(this);

        // ---------- settings ----------
        void LoadSettings()
        {
            try { if (File.Exists(SettingsPath)) Settings = JsonConvert.DeserializeObject<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings(); }
            catch { Settings = new Settings(); }
            if (Settings.Devices == null) Settings.Devices = new List<DeviceSettings>();
        }

        public void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
                File.WriteAllText(SettingsPath, JsonConvert.SerializeObject(Settings, Formatting.Indented));
            }
            catch { }
        }

        /// <summary>Copy enabled outputs and channel names from ShakeIt Bass Shakers' active profile.</summary>
        public bool ImportFromShakeIt(out string message)
        {
            try
            {
                var root = JObject.Parse(File.ReadAllText(ShakeItPath));
                var activeId = (string)root["activeProfileId"];
                var profile = (root["Profiles"] as JArray)?.FirstOrDefault(p => (string)p["ProfileId"] == activeId);
                var outputs = (profile?["OutputManager"]?["ChannelsSettingsV3"] ?? root["OutputManager"]?["ChannelsSettingsV3"]) as JArray;
                if (outputs == null) { message = "No ShakeIt outputs found"; return false; }

                var live = new Dictionary<string, MMDevice>(StringComparer.OrdinalIgnoreCase);
                try { foreach (var d in ListDevices()) live[d.ID] = d; }
                catch (Exception ex) { Log("Listing audio devices failed: " + ex.Message); }
                var result = new List<DeviceSettings>();
                foreach (var o in outputs.Where(o => (bool?)o["IsEnabled"] == true))
                {
                    var id = (string)o["OutputId"];
                    var ds = new DeviceSettings { DeviceId = id, Name = (string)o["Name"], Enabled = true };
                    int channels = 8;
                    try { if (live.TryGetValue(id, out var dev)) channels = dev.AudioClient.MixFormat.Channels; }
                    catch (Exception ex) { Log($"Reading channel count of {ds.Name} failed: {ex.Message}"); }

                    int mode = (int?)o["AudioMode"] ?? 3;
                    string[] modeKeys = mode == 3 ? new[] { "Custom" } : mode == 2 ? new[] { "Quad" } : mode == 1 ? new[] { "Stereo" } : new[] { "Mono", "Stereo" };
                    var maps = o["GlobalChannelsSettings"] as JObject;
                    string store = modeKeys.Select(k => (string)maps?[k]?["MapsStore"]).FirstOrDefault(s => s != null)
                                   ?? maps?.Properties().Select(p => (string)p.Value["MapsStore"]).FirstOrDefault();
                    var parsed = (store ?? "").Split('|').Where(s => s.Length > 0).Select(s => s.Split(';')).ToList();

                    for (int c = 0; c < channels; c++)
                    {
                        var e = parsed.FirstOrDefault(p => p.Length > 3 && p[0] == c.ToString());
                        bool on = e != null && e[1] == "1";
                        string name = e != null && e[3].Length > 0 ? e[3] : DefaultChannelName(c);
                        if (name.IndexOf("not active", StringComparison.OrdinalIgnoreCase) >= 0) on = false;
                        double gain = e != null && double.TryParse(e[2], out var g) ? g : 100;
                        ds.Channels.Add(new ChannelSettings { Name = name, Dealt = on, Taken = on, Gain = gain });
                    }
                    result.Add(ds);
                }
                if (result.Count == 0) { message = "ShakeIt has no enabled outputs"; return false; }
                Settings.Devices = result;
                message = $"Imported {result.Count} output(s) from ShakeIt profile '{(string)profile?["Name"]}'";
                return true;
            }
            catch (Exception ex) { message = "Import failed: " + ex; return false; }
        }

        public static void Log(string msg)
        {
            try { SimHub.Logging.Current.Info("[DD2Haptics] " + msg); } catch { }
        }

        /// <summary>True if at least one channel of an enabled output plays this kind of hit.</summary>
        public bool HasRouting(bool taken) =>
            Settings.Devices.Any(d => d.Enabled && d.Channels.Any(c => taken ? c.Taken : c.Dealt));

        public static string DefaultChannelName(int c)
        {
            string[] n = { "Front Left", "Front Right", "Center", "LFE", "Rear Left", "Rear Right", "Side Left", "Side Right" };
            return c < n.Length ? n[c] : "Channel " + (c + 1);
        }

        /// <summary>Make sure a DeviceSettings has one ChannelSettings per hardware channel.</summary>
        public static void EnsureChannels(DeviceSettings ds, int channels)
        {
            while (ds.Channels.Count < channels) ds.Channels.Add(new ChannelSettings { Name = DefaultChannelName(ds.Channels.Count), Dealt = true, Taken = true });
        }

        // ---------- audio ----------
        public static MMDevice[] ListDevices()
        {
            using (var en = new MMDeviceEnumerator())
                return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToArray();
        }

        public void StartAudio()
        {
            lock (_audioLock)
            {
                StopAudio();
                var msgs = new List<string>();
                var live = ListDevices();
                foreach (var ds in Settings.Devices.Where(d => d.Enabled))
                {
                    var dev = live.FirstOrDefault(d => string.Equals(d.ID, ds.DeviceId, StringComparison.OrdinalIgnoreCase))
                              ?? live.FirstOrDefault(d => d.FriendlyName == ds.Name);
                    if (dev == null) { msgs.Add(ds.Name + ": not connected"); continue; }
                    try
                    {
                        var mix = dev.AudioClient.MixFormat;
                        EnsureChannels(ds, mix.Channels);
                        var mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels)) { ReadFully = true };
                        var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 20);
                        o.Init(new FloatToDeviceFormat(mixer, mix));
                        o.Play();
                        _outputs.Add(new Output { Cfg = ds, Out = o, Mixer = mixer, Channels = mix.Channels });
                        msgs.Add($"{dev.FriendlyName}: {mix.Channels} ch OK");
                    }
                    catch (Exception ex) { msgs.Add(ds.Name + ": " + ex.Message); }
                }
                Status = msgs.Count == 0 ? "No outputs enabled" : string.Join("   •   ", msgs);
            }
        }

        void StopAudio()
        {
            lock (_audioLock)
            {
                foreach (var o in _outputs) { try { o.Out.Stop(); o.Out.Dispose(); } catch { } }
                _outputs.Clear();
            }
        }

        public void Trigger(string kind, double intensity) => Trigger(kind, intensity, null, -1);

        /// <summary>Fire a pulse. If onlyDevice/onlyChannel are given, play just there (channel test).</summary>
        public void Trigger(string kind, double intensity, DeviceSettings onlyDevice, int onlyChannel)
        {
            if (onlyDevice == null)
            {
                _hitCount++;
                _lastKind = kind;
                _lastIntensity = Math.Max(0, Math.Min(1, intensity));
                _lastHitUtc = DateTime.UtcNow;
                if (!Settings.Enabled) return;
            }
            double amp = Math.Max(0, Math.Min(1, intensity)) * Settings.Volume;
            double freq = kind == "taken" ? Settings.TakenFrequency : kind == "dealt" ? Settings.DealtFrequency : Settings.OtherFrequency;
            Output[] outs;
            lock (_audioLock) outs = _outputs.ToArray();
            foreach (var o in outs)
            {
                if (onlyDevice != null && o.Cfg != onlyDevice) continue;
                var gains = new float[o.Channels];
                bool any = false;
                for (int c = 0; c < o.Channels && c < o.Cfg.Channels.Count; c++)
                {
                    var ch = o.Cfg.Channels[c];
                    bool on = onlyChannel >= 0 ? c == onlyChannel : (kind == "taken" ? ch.Taken : ch.Dealt);
                    if (on) { gains[c] = (float)(ch.Gain / 100.0); any = true; }
                }
                if (any) o.Mixer.AddMixerInput(new Thump(o.Mixer.WaveFormat, freq, Settings.DurationMs, amp, gains));
            }
        }

        // ---------- game link ----------
        void WatchLoop()
        {
            DateTime lastWrite = DateTime.MinValue;
            bool first = true;
            while (_running)
            {
                try
                {
                    var path = Settings.HitFile;
                    if (File.Exists(path))
                    {
                        var w = File.GetLastWriteTimeUtc(path);
                        if (w != lastWrite)
                        {
                            lastWrite = w;
                            _lastFileWriteUtc = w;
                            string text;
                            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var sr = new StreamReader(fs)) text = sr.ReadToEnd();
                            var parts = text.Trim().Split('|');
                            if (parts.Length >= 3 && long.TryParse(parts[0], out var seq))
                            {
                                if (!first && seq != _lastSeq)
                                {
                                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out var inten);
                                    Trigger(parts[1], inten);
                                }
                                _lastSeq = seq;
                                first = false;
                            }
                        }
                    }
                }
                catch { /* file mid-write; retry next tick */ }
                Thread.Sleep(4);
            }
        }
    }

    /// <summary>Short low-frequency punch: fast attack, exponential decay, slight pitch drop; per-channel gains.</summary>
    class Thump : ISampleProvider
    {
        readonly int _total, _channels;
        readonly double _f0, _amp, _rate;
        readonly float[] _gains;
        int _pos;
        double _phase;

        public Thump(WaveFormat fmt, double freq, double durationMs, double amp, float[] gains)
        {
            WaveFormat = fmt;
            _rate = fmt.SampleRate;
            _channels = fmt.Channels;
            _f0 = freq;
            _amp = amp;
            _gains = gains;
            _total = (int)(_rate * durationMs / 1000.0);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = Math.Min(count / _channels, _total - _pos);
            if (frames <= 0) return 0;
            for (int i = 0; i < frames; i++, _pos++)
            {
                double t = _pos / (double)_total;
                double env = Math.Min(1.0, _pos / (_rate * 0.004)) * Math.Exp(-4.0 * t);
                double f = _f0 * (1.25 - 0.25 * t);
                _phase += 2 * Math.PI * f / _rate;
                float s = (float)(Math.Sin(_phase) * env * _amp);
                int b = offset + i * _channels;
                for (int c = 0; c < _channels; c++) buffer[b + c] = s * _gains[c];
            }
            return frames * _channels;
        }
    }

    /// <summary>Feeds float samples to WASAPI using the device's own mix format (needed for >2 channels).</summary>
    class FloatToDeviceFormat : IWaveProvider
    {
        readonly ISampleProvider _src;
        float[] _buf = new float[0];
        public FloatToDeviceFormat(ISampleProvider src, WaveFormat deviceFormat) { _src = src; WaveFormat = deviceFormat; }
        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            int samples = count / 4;
            if (_buf.Length < samples) _buf = new float[samples];
            int read = _src.Read(_buf, 0, samples);
            Buffer.BlockCopy(_buf, 0, buffer, offset, read * 4);
            return read * 4;
        }
    }
}
