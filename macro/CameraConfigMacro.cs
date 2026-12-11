// Camera configuration macro for Genetec Security Center 5.13
//
// Reads CameraTemplateBatch XML files from C:\CameraConfig\, looks up each camera
// in Security Center, works out the target settings from the camera's template
// flag (C:\CameraConfig\templates.xml), and logs or applies the changes.
//
// Mode parameter (set it on the macro's Default parameters in Config Tool):
//   Discover - changes nothing. Logs the SDK properties and methods of each
//              matched camera, its streams and its video unit, so we can find
//              supported resolutions, WiseStream, codec and network settings.
//   DryRun   - (default) changes nothing. Logs current vs target for every setting.
//   Apply    - writes the settings the macro knows how to write, reads them back,
//              and logs changed / unchanged / failed per setting.
//
// Written in conservative C# (no C# 6 features) so the macro compiler accepts it.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml;
using Genetec.Sdk;
using Genetec.Sdk.Entities;
using Genetec.Sdk.Entities.Video;
using Genetec.Sdk.Entities.Video.HardwareSpecific;
using Genetec.Sdk.Entities.Video.HardwareSpecific.Axis;
using Genetec.Sdk.Entities.Video.HardwareSpecific.Hanwha;
using Genetec.Sdk.Queries;
using Genetec.Sdk.Scripting;

public class CameraConfigMacro : UserMacro
{
    // #########################################################################
    // ##  SETTINGS - everything you may want to change is in this block.      ##
    // ##  Target camera values (frame rate, bit rate, WiseStream, ...) live   ##
    // ##  in templates.xml, not here.                                         ##
    // #########################################################################

    // Folder the macro reads XML files from. Created if it doesn't exist.
    private const string RootFolder = @"C:\CameraConfig\";

    // File in RootFolder holding the per-template target settings.
    private const string TemplatesFileName = "templates.xml";

    // Sub-folder of RootFolder for log files. Created if it doesn't exist.
    private const string LogFolderName = "Logs";

    // Log file name: <LogFilePrefix>_<date>_<time>_<mode>.log
    private const string LogFilePrefix = "CameraConfig";

    // Mode used when the Mode parameter is empty: "Discover", "DryRun" or "Apply".
    private const string DefaultMode = "DryRun";

    // Skip a camera when its video unit's IP doesn't match the IP in the XML.
    private static readonly bool RequireIpMatch = true;

    // Never raise a stream above the camera's current primary resolution
    // (interim rule until supported resolutions can be read from Security Center).
    private static readonly bool CapResolutionAtCurrent = true;

    // Change stream codecs (e.g. H.265 -> H.264) in Apply mode.
    private static readonly bool ApplyCodecChanges = true;

    // Change WiseStream (Hanwha) / ZipStream (Axis) in Apply mode.
    private static readonly bool ApplyCodecEnhancements = true;

    // Change per-stream video settings (resolution, frame rate, quality, bit rate, key frame) in Apply mode.
    private static readonly bool ApplyStreamSettings = true;

    // Discover mode marks SDK members whose names contain any of these words with "**".
    private static readonly string[] DiscoverKeywords = { "resolution", "wise", "zip", "codec", "compression", "rtsp", "tcp", "transport", "network", "bitrate", "cbr", "vbr", "constant", "keyframe", "enhancement", "capabilit", "supported" };

    // #########################################################################
    // ##  END OF SETTINGS                                                     ##
    // #########################################################################

    // Macro parameter (set in Config Tool): Discover, DryRun or Apply. Empty = DefaultMode.
    public string Mode { get; set; }

    private StreamWriter m_log;
    private string m_mode;
    private int m_changed, m_unchanged, m_failed, m_skipped;

    public override void Execute()
    {
        m_mode = NormalizeMode(Mode);

        try
        {
            System.IO.Directory.CreateDirectory(RootFolder);
            string logFolder = System.IO.Path.Combine(RootFolder, LogFolderName);
            System.IO.Directory.CreateDirectory(logFolder);
            string logPath = System.IO.Path.Combine(logFolder,
                LogFilePrefix + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + m_mode + ".log");
            m_log = new StreamWriter(logPath, false, Encoding.UTF8);
            m_log.AutoFlush = true;
        }
        catch (Exception ex)
        {
            // Nowhere to log. Let Security Center show the failure.
            throw new InvalidOperationException("Could not create " + RootFolder + " or its Logs folder: " + ex.Message, ex);
        }

        try
        {
            WriteLog("Camera configuration macro started. Mode: " + m_mode);
            RunMacro();
            WriteLog("");
            WriteLog(string.Format("Done. Changed: {0}  Unchanged: {1}  Failed: {2}  Skipped: {3}",
                m_changed, m_unchanged, m_failed, m_skipped));
        }
        catch (Exception ex)
        {
            WriteLog("FATAL: " + ex);
        }
    }

    protected override void CleanUp()
    {
        if (m_log != null)
        {
            m_log.Dispose();
            m_log = null;
        }
    }

    // =========================================================================
    // Main flow
    // =========================================================================

    private void RunMacro()
    {
        string templatesPath = System.IO.Path.Combine(RootFolder, TemplatesFileName);
        if (!System.IO.File.Exists(templatesPath))
        {
            WriteLog("No " + TemplatesFileName + " in " + RootFolder + ". Copy config/templates.xml from the repository there. Nothing to do.");
            return;
        }

        TemplateSet templates = TemplateSet.Load(templatesPath);
        WriteLog("Loaded templates: " + string.Join(", ", templates.Templates.Keys.ToArray()));

        List<string> inputFiles = System.IO.Directory.GetFiles(RootFolder, "*.xml")
            .Where(f => !string.Equals(System.IO.Path.GetFileName(f), TemplatesFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .ToList();

        if (inputFiles.Count == 0)
        {
            WriteLog("No camera XML files in " + RootFolder + ". Nothing to do.");
            return;
        }

        LoadCameras();

        foreach (string file in inputFiles)
        {
            ProcessFile(file, templates);
        }

        if (templates.ArchiverCleanupDays.HasValue)
        {
            WriteLog("");
            WriteLog("ARCHIVERS: standard says automatic cleanup = " + templates.ArchiverCleanupDays.Value +
                " days. Not applied by this version; set it on each Archiver role in Config Tool.");
        }
    }

    private void ProcessFile(string path, TemplateSet templates)
    {
        WriteLog("");
        WriteLog("==== File: " + System.IO.Path.GetFileName(path));

        XmlDocument doc = new XmlDocument();
        try
        {
            doc.Load(path);
        }
        catch (Exception ex)
        {
            WriteLog("  Could not read XML: " + ex.Message);
            m_skipped++;
            return;
        }

        if (doc.DocumentElement == null || doc.DocumentElement.Name != "CameraTemplateBatch")
        {
            WriteLog("  Not a CameraTemplateBatch file. Skipped.");
            m_skipped++;
            return;
        }

        foreach (XmlElement camElement in doc.DocumentElement.SelectNodes("Camera"))
        {
            string flag = camElement.GetAttribute("templateFlag");
            XmlElement match = camElement.SelectSingleNode("Match") as XmlElement;
            if (match == null)
            {
                WriteLog("  Camera entry without <Match>. Skipped.");
                m_skipped++;
                continue;
            }

            string name = match.GetAttribute("name");
            string ip = match.GetAttribute("ipAddress");
            WriteLog("");
            WriteLog("-- Camera '" + name + "' (template " + flag + ", IP " + ip + ")");

            Template template;
            if (!templates.Templates.TryGetValue(flag ?? "", out template))
            {
                WriteLog("   No template named '" + flag + "' in templates.xml. Skipped.");
                m_skipped++;
                continue;
            }

            Camera camera = FindCamera(name, ip);
            if (camera == null)
            {
                m_skipped++;
                continue;
            }

            try
            {
                ProcessCamera(camera, template, templates);
            }
            catch (Exception ex)
            {
                WriteLog("   FAILED: " + ex.Message);
                m_failed++;
            }
        }
    }

    // =========================================================================
    // Finding cameras
    // =========================================================================

    private void LoadCameras()
    {
        // Same pattern as Genetec's DAP samples: an EntityConfiguration query fills the entity cache.
        EntityConfigurationQuery query = (EntityConfigurationQuery)Sdk.ReportManager.CreateReportQuery(ReportType.EntityConfiguration);
        query.EntityTypeFilter.Add(EntityType.Camera);
        query.DownloadAllRelatedData = true;
        query.PageSize = 1000;
        query.Page = 1;

        int total = 0;
        QueryCompletedEventArgs args;
        do
        {
            args = query.EndQuery(query.BeginQuery(null, null));
            total += args.Data.Rows.Count;
            query.Page++;
        } while (args.Data.Rows.Count >= query.PageSize);

        WriteLog("Loaded " + total + " cameras from Security Center.");
    }

    private Camera FindCamera(string name, string ip)
    {
        List<Camera> byName = Sdk.GetEntities(EntityType.Camera).OfType<Camera>()
            .Where(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (byName.Count == 0)
        {
            WriteLog("   Not found in Security Center by name. Skipped.");
            return null;
        }

        // Narrow by the video unit's IP when there is more than one, and always report a mismatch.
        List<Camera> byIp = byName.Where(c => string.Equals(GetUnitIp(c), ip, StringComparison.OrdinalIgnoreCase)).ToList();

        if (byName.Count > 1)
        {
            if (byIp.Count == 1)
            {
                return byIp[0];
            }
            WriteLog("   " + byName.Count + " cameras share this name and the IP doesn't single one out. Skipped.");
            return null;
        }

        Camera camera = byName[0];
        string unitIp = GetUnitIp(camera);
        if (RequireIpMatch && !string.IsNullOrEmpty(ip) && !string.Equals(unitIp, ip, StringComparison.OrdinalIgnoreCase))
        {
            WriteLog("   Name matches but unit IP is " + (unitIp ?? "unknown") + ", XML says " + ip + ". Skipped to be safe.");
            return null;
        }
        return camera;
    }

    private VideoUnit GetUnit(Camera camera)
    {
        return Sdk.GetEntity(camera.Unit) as VideoUnit;
    }

    private string GetUnitIp(Camera camera)
    {
        VideoUnit unit = GetUnit(camera);
        if (unit == null || unit.IPAddress == null)
        {
            return null;
        }
        return unit.IPAddress.ToString();
    }

    // =========================================================================
    // Per camera
    // =========================================================================

    private void ProcessCamera(Camera camera, Template template, TemplateSet templates)
    {
        VideoUnit unit = GetUnit(camera);
        string manufacturer = unit != null ? unit.Manufacturer : "";
        WriteLog("   Unit: " + (unit != null ? unit.Name : "(none)") + ", " + manufacturer + " " + (unit != null ? unit.Model : ""));

        List<VideoStream> streams = GetStreams(camera);
        VideoStream primary = PickPrimary(camera, streams);
        VideoStream secondary = streams.FirstOrDefault(s => primary == null || s.Guid != primary.Guid);

        if (m_mode == "Discover")
        {
            Discover(camera, unit, streams);
            return;
        }

        // The current primary resolution is treated as the camera's maximum (interim rule).
        Resolution cameraMax = primary != null ? CurrentResolution(primary) : null;

        StreamTemplate primaryTemplate = template.GetStream("Primary");
        StreamTemplate secondaryTemplate = template.GetStream("Secondary");

        if (primaryTemplate != null)
        {
            if (primary == null) { WriteLog("   No primary (recording) stream found."); m_skipped++; }
            else ApplyStream("Primary", primary, primaryTemplate, cameraMax);
        }

        if (secondaryTemplate != null)
        {
            if (secondary == null) { WriteLog("   Camera has no second stream. Secondary settings skipped."); m_skipped++; }
            else ApplyStream("Secondary", secondary, secondaryTemplate, cameraMax);
        }

        ApplyHardwareSettings(camera, manufacturer, templates, primaryTemplate);
    }

    private List<VideoStream> GetStreams(Camera camera)
    {
        List<VideoStream> result = new List<VideoStream>();
        foreach (VideoStreamUsage usage in camera.StreamUsages)
        {
            VideoStream stream = Sdk.GetEntity(usage.Stream) as VideoStream;
            if (stream != null && !result.Any(s => s.Guid == stream.Guid))
            {
                result.Add(stream);
            }
        }
        return result;
    }

    private VideoStream PickPrimary(Camera camera, List<VideoStream> streams)
    {
        foreach (VideoStreamUsage usage in camera.StreamUsages)
        {
            if (usage.Usage.ToString().IndexOf("Recording", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                VideoStream stream = streams.FirstOrDefault(s => s.Guid == usage.Stream);
                if (stream != null) return stream;
            }
        }
        return streams.FirstOrDefault();
    }

    private string UsagesOf(Camera camera, VideoStream stream)
    {
        return string.Join("/", camera.StreamUsages.Where(u => u.Stream == stream.Guid).Select(u => u.Usage.ToString()).ToArray());
    }

    // =========================================================================
    // Per stream
    // =========================================================================

    private void ApplyStream(string role, VideoStream stream, StreamTemplate t, Resolution cameraMax)
    {
        WriteLog("   " + role + " stream: " + stream.Name + " (codec " + stream.VideoCompressionAlgorithm + ")");

        List<VideoCompressionConfiguration> configs = stream.VideoCompressions.ToList();
        if (configs.Count == 0)
        {
            WriteLog("     No video configuration on this stream. Skipped.");
            m_skipped++;
            return;
        }

        // Resolution target.
        Resolution current = new Resolution(configs[0].ResolutionX, configs[0].ResolutionY);
        Resolution targetRes = null;
        if (t.ResolutionIsCurrent)
        {
            targetRes = current;
        }
        else if (t.Resolution != null)
        {
            targetRes = t.Resolution;
            if (CapResolutionAtCurrent && cameraMax != null && targetRes.Pixels > cameraMax.Pixels)
            {
                WriteLog("     Resolution target " + targetRes + " is above the camera's current max " + cameraMax + "; capped at " + cameraMax + ".");
                targetRes = cameraMax;
            }
        }

        // Bit rate tier uses the resolution the stream will end up at.
        int? targetBitRate = t.MaxBitRateFor(targetRes ?? current);

        for (int i = 0; i < configs.Count; i++)
        {
            VideoCompressionConfiguration c = configs[i];
            string label = configs.Count > 1 ? "     [schedule " + (i + 1) + "] " : "     ";

            List<Change> changes = new List<Change>();
            if (targetRes != null && (c.ResolutionX != targetRes.Width || c.ResolutionY != targetRes.Height))
            {
                changes.Add(new Change("ResolutionX", c.ResolutionX, targetRes.Width));
                changes.Add(new Change("ResolutionY", c.ResolutionY, targetRes.Height));
            }
            if (t.FrameRate.HasValue) AddIfDifferent(changes, c, "FrameRate", t.FrameRate.Value);
            if (t.ImageQuality.HasValue) AddIfDifferent(changes, c, "ImageQuality", t.ImageQuality.Value);
            if (targetBitRate.HasValue) AddIfDifferent(changes, c, "BitRate", targetBitRate.Value);
            if (t.KeyFrameInterval.HasValue) AddIfDifferent(changes, c, "KeyframeInterval", t.KeyFrameInterval.Value);

            WriteLog(label + "Current: " + Describe(c));
            if (t.KeyFrameUnit != null)
            {
                WriteLog(label + "Key frame unit: target " + t.KeyFrameUnit + " (checked in Apply if the SDK exposes a unit property).");
            }
            if (t.ConstantBitRate.HasValue)
            {
                WriteLog(label + "Constant bit rate: target " + (t.ConstantBitRate.Value ? "On" : "Off") + ". Not applied by this version.");
            }

            if (changes.Count == 0)
            {
                WriteLog(label + "Already matches the template.");
                m_unchanged++;
                continue;
            }

            foreach (Change ch in changes)
            {
                WriteLog(label + ch.Property + ": " + ch.From + " -> " + ch.To);
            }

            if (m_mode != "Apply")
            {
                continue;
            }
            if (!ApplyStreamSettings)
            {
                WriteLog(label + "Not applied (ApplyStreamSettings = false).");
                m_skipped++;
                continue;
            }

            ApplyChanges(stream, c, changes, t.KeyFrameUnit, label);
        }

        if (t.Usages.Count > 0)
        {
            WriteLog("     Stream usage target: " + string.Join("/", t.Usages.ToArray()) + ". Not applied by this version.");
        }
        if (t.NetworkSetting != null)
        {
            WriteLog("     Network setting target: " + t.NetworkSetting + ". Not applied by this version.");
        }
    }

    // =========================================================================
    // Hardware-specific settings: codec per stream, WiseStream (Hanwha), ZipStream (Axis)
    //
    // Confirmed from Genetec's DAP CameraSample: camera.HardwareCapabilities,
    // camera.GetHardwareConfiguration(), HanwhaCameraCapabilities.WiseStreamSupported,
    // HanwhaCameraConfiguration.WiseStreamMode, CodecConfig and CodecChangeCapabilities.
    // NOT confirmed: how a changed configuration is saved. Apply mode sets the values and
    // then calls the camera's Set...HardwareConfiguration method if one exists, and reads back.
    // =========================================================================

    private void ApplyHardwareSettings(Camera camera, string manufacturer, TemplateSet templates, StreamTemplate primaryTemplate)
    {
        HardwareSpecificConfiguration config = camera.GetHardwareConfiguration();
        HardwareSpecificCapabilities caps = camera.HardwareCapabilities;
        if (config == null)
        {
            WriteLog("   Hardware settings: none exposed for this camera (codec / WiseStream / ZipStream not checked).");
            return;
        }

        List<Change> changes = new List<Change>();
        List<System.Action> writes = new List<System.Action>();

        // ---- Codec: the standard says set all streams to H.264.
        string targetCodec = primaryTemplate != null ? primaryTemplate.Codec : null;
        if (ApplyCodecChanges && !string.IsNullOrEmpty(targetCodec) && config.CodecConfig != null)
        {
            Array codecs = config.CodecConfig;
            IList supportedByStream = caps != null && caps.CodecChangeCapabilities != null
                ? caps.CodecChangeCapabilities.CodecCapabilitiesByStream as IList
                : null;
            for (int i = 0; i < codecs.Length; i++)
            {
                object current = codecs.GetValue(i);
                if (CodecMatches(current, targetCodec))
                {
                    WriteLog("   Hardware stream " + (i + 1) + " codec: " + current + " (already " + targetCodec + ")");
                    continue;
                }
                object target = null;
                if (supportedByStream != null && i < supportedByStream.Count && supportedByStream[i] is IEnumerable)
                {
                    foreach (object option in (IEnumerable)supportedByStream[i])
                    {
                        if (CodecMatches(option, targetCodec)) { target = option; break; }
                    }
                }
                if (target == null && current != null && current.GetType().IsEnum)
                {
                    target = Enum.GetValues(current.GetType()).Cast<object>().FirstOrDefault(v => CodecMatches(v, targetCodec));
                }
                if (target == null)
                {
                    WriteLog("   Hardware stream " + (i + 1) + " codec: " + current + ", target " + targetCodec + " is not offered for this stream. Skipped.");
                    m_skipped++;
                    continue;
                }
                int index = i;
                object value = target;
                changes.Add(new Change("Hardware stream " + (i + 1) + " codec", current, target));
                writes.Add(delegate { codecs.SetValue(value, index); });
            }
        }

        // ---- WiseStream: Hanwha only, Medium whenever supported.
        CodecEnhancement wise = FindEnhancement(templates, "WiseStream");
        HanwhaCameraCapabilities hanwhaCaps = caps as HanwhaCameraCapabilities;
        HanwhaCameraConfiguration hanwha = config as HanwhaCameraConfiguration;
        if (ApplyCodecEnhancements && wise != null && IsManufacturer(manufacturer, wise.Manufacturer))
        {
            if (hanwhaCaps == null || hanwha == null || !hanwhaCaps.WiseStreamSupported)
            {
                WriteLog("   WiseStream: not supported by this camera. Skipped.");
            }
            else
            {
                AddEnumChange(changes, writes, hanwha, "WiseStreamMode", wise.Value, "WiseStream");
            }
        }

        // ---- ZipStream: Axis only. The DAP sample doesn't show a ZipStream property, so look for one.
        CodecEnhancement zip = FindEnhancement(templates, "ZipStream");
        if (ApplyCodecEnhancements && zip != null && IsManufacturer(manufacturer, zip.Manufacturer))
        {
            PropertyInfo zipProp = config.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(p => p.Name.IndexOf("ZipStream", StringComparison.OrdinalIgnoreCase) >= 0 && p.PropertyType.IsEnum);
            if (!(config is AxisCameraConfiguration) || zipProp == null)
            {
                WriteLog("   ZipStream: not exposed for this camera. Skipped (run Discover to check).");
                m_skipped++;
            }
            else
            {
                AddEnumChange(changes, writes, config, zipProp.Name, zip.Value, "ZipStream");
            }
        }

        if (changes.Count == 0)
        {
            return;
        }
        foreach (Change ch in changes)
        {
            WriteLog("   " + ch.Property + ": " + ch.From + " -> " + ch.To);
        }
        if (m_mode != "Apply")
        {
            return;
        }

        string saveNote = null;
        try
        {
            Sdk.TransactionManager.ExecuteTransaction(delegate
            {
                foreach (System.Action w in writes) w();
                MethodInfo save = camera.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name.StartsWith("Set") && m.Name.IndexOf("HardwareConfiguration", StringComparison.OrdinalIgnoreCase) >= 0
                                         && m.GetParameters().Length == 1
                                         && m.GetParameters()[0].ParameterType.IsAssignableFrom(config.GetType()));
                if (save != null)
                {
                    save.Invoke(camera, new object[] { config });
                    saveNote = "saved with " + save.Name;
                }
                else
                {
                    saveNote = "no Set...HardwareConfiguration method found; values were set on the configuration object only";
                }
            });
        }
        catch (Exception ex)
        {
            WriteLog("   Hardware settings FAILED to write: " + (ex.InnerException ?? ex).Message);
            m_failed++;
            return;
        }
        WriteLog("   Hardware settings: " + saveNote);

        // Read back.
        HardwareSpecificConfiguration after = camera.GetHardwareConfiguration();
        WriteLog("   Hardware settings after: codecs [" + FormatValue(after != null ? after.CodecConfig : null).Trim('[', ']') + "]"
            + (after is HanwhaCameraConfiguration ? ", WiseStream " + ((HanwhaCameraConfiguration)after).WiseStreamMode : ""));
        bool ok = after != null && changes.All(ch => VerifyHardwareChange(after, ch));
        if (ok) { WriteLog("   Hardware settings changed."); m_changed++; }
        else { WriteLog("   Hardware settings NOT ACCEPTED (see values above)."); m_failed++; }
    }

    private bool VerifyHardwareChange(HardwareSpecificConfiguration after, Change ch)
    {
        if (ch.Property.StartsWith("Hardware stream"))
        {
            int index = int.Parse(ch.Property.Split(' ')[2], CultureInfo.InvariantCulture) - 1;
            return after.CodecConfig != null && index < after.CodecConfig.Length && Equals(after.CodecConfig.GetValue(index), ch.To);
        }
        object now = ReadProperty(after, ch.Property == "WiseStream" ? "WiseStreamMode" : ch.Property);
        return now != null && Equals(now, ch.To);
    }

    private void AddEnumChange(List<Change> changes, List<System.Action> writes, object config, string property, string wanted, string label)
    {
        PropertyInfo p = FindProperty(config, property);
        object current = p != null ? p.GetValue(config, null) : null;
        if (p == null || current == null || !p.PropertyType.IsEnum)
        {
            WriteLog("   " + label + ": property not found. Skipped.");
            m_skipped++;
            return;
        }
        string name = Enum.GetNames(p.PropertyType).FirstOrDefault(n => n.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0);
        if (name == null)
        {
            WriteLog("   " + label + ": no '" + wanted + "' option (options: " + string.Join(", ", Enum.GetNames(p.PropertyType)) + "). Skipped.");
            m_skipped++;
            return;
        }
        object target = Enum.Parse(p.PropertyType, name);
        if (Equals(current, target))
        {
            WriteLog("   " + label + ": already " + current);
            return;
        }
        if (!p.CanWrite)
        {
            WriteLog("   " + label + ": " + current + " -> " + target + ", but the property is read-only in the SDK. Skipped.");
            m_skipped++;
            return;
        }
        changes.Add(new Change(label, current, target));
        writes.Add(delegate { p.SetValue(config, target, null); });
    }

    private static CodecEnhancement FindEnhancement(TemplateSet templates, string setting)
    {
        return templates.Enhancements.FirstOrDefault(e => string.Equals(e.Setting, setting, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsManufacturer(string actual, string wanted)
    {
        return !string.IsNullOrEmpty(actual) && actual.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool CodecMatches(object codec, string wanted)
    {
        if (codec == null || wanted == null) return false;
        string a = codec.ToString().Replace(".", "").Replace(" ", "").ToUpperInvariant();
        string b = wanted.Replace(".", "").Replace(" ", "").ToUpperInvariant();
        return a.Contains(b);
    }

    private void AddIfDifferent(List<Change> changes, object config, string property, int target)
    {
        object current = ReadProperty(config, property);
        if (current == null)
        {
            WriteLog("     (" + property + " not found on this SDK object)");
            return;
        }
        int currentInt;
        try { currentInt = Convert.ToInt32(current, CultureInfo.InvariantCulture); }
        catch { currentInt = int.MinValue; }
        if (currentInt != target)
        {
            changes.Add(new Change(property, current, target));
        }
    }

    // Writes the changes inside one transaction, then reads them back.
    // Which SDK call persists a VideoCompressionConfiguration is not confirmed, so this
    // sets the properties on the object and, if the stream has a method that takes a
    // VideoCompressionConfiguration (for example a Set/Update method), calls it too.
    private void ApplyChanges(VideoStream stream, VideoCompressionConfiguration config, List<Change> changes, string keyFrameUnit, string label)
    {
        List<string> notes = new List<string>();
        try
        {
            Sdk.TransactionManager.ExecuteTransaction(delegate
            {
                foreach (Change ch in changes)
                {
                    string err = WriteProperty(config, ch.Property, ch.To);
                    if (err != null) notes.Add(ch.Property + ": " + err);
                }
                if (keyFrameUnit != null)
                {
                    string err = WriteEnumByName(config, new[] { "KeyframeIntervalUnit", "KeyFrameIntervalUnit", "KeyframeIntervalUnits", "KeyFrameIntervalUnits" }, keyFrameUnit);
                    if (err != null) notes.Add("Key frame unit: " + err);
                }

                MethodInfo setter = stream.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name.IndexOf("VideoCompression", StringComparison.OrdinalIgnoreCase) >= 0
                                         && (m.Name.StartsWith("Set") || m.Name.StartsWith("Update"))
                                         && m.GetParameters().Length == 1
                                         && m.GetParameters()[0].ParameterType.IsAssignableFrom(config.GetType()));
                if (setter != null)
                {
                    setter.Invoke(stream, new object[] { config });
                    notes.Add("called " + setter.Name);
                }
            });
        }
        catch (Exception ex)
        {
            WriteLog(label + "FAILED to write: " + ex.Message);
            m_failed++;
            return;
        }

        foreach (string n in notes) WriteLog(label + "note: " + n);

        // Read back from a fresh copy of the stream.
        VideoStream fresh = Sdk.GetEntity(stream.Guid) as VideoStream;
        VideoCompressionConfiguration after = fresh != null
            ? fresh.VideoCompressions.FirstOrDefault(v => v.Schedule == config.Schedule)
            : null;
        if (after == null)
        {
            WriteLog(label + "Could not read the stream back to verify.");
            m_failed++;
            return;
        }

        bool allOk = true;
        foreach (Change ch in changes)
        {
            object now = ReadProperty(after, ch.Property);
            bool ok = now != null && Convert.ToInt32(now, CultureInfo.InvariantCulture) == Convert.ToInt32(ch.To, CultureInfo.InvariantCulture);
            if (!ok)
            {
                allOk = false;
                WriteLog(label + "NOT ACCEPTED: " + ch.Property + " is " + (now ?? "unknown") + " after write (wanted " + ch.To + ").");
            }
        }
        WriteLog(label + "After: " + Describe(after));
        if (allOk) { WriteLog(label + "Changed."); m_changed++; }
        else m_failed++;
    }

    private string Describe(VideoCompressionConfiguration c)
    {
        return string.Format(CultureInfo.InvariantCulture, "{0}x{1}, {2} fps, quality {3}, {4} kbit/s, key frame {5}",
            c.ResolutionX, c.ResolutionY, c.FrameRate, c.ImageQuality, c.BitRate, c.KeyframeInterval);
    }

    private Resolution CurrentResolution(VideoStream stream)
    {
        VideoCompressionConfiguration c = stream.VideoCompressions.FirstOrDefault();
        return c == null ? null : new Resolution(c.ResolutionX, c.ResolutionY);
    }

    // =========================================================================
    // Discover mode: dump what the SDK exposes, so the next version can use it.
    // =========================================================================


    private void Discover(Camera camera, VideoUnit unit, List<VideoStream> streams)
    {
        DumpObject("Camera", camera, 0);
        if (camera.HardwareCapabilities != null) DumpObject("Camera.HardwareCapabilities", camera.HardwareCapabilities, 1);
        if (camera.HardwareCapabilities != null && camera.HardwareCapabilities.CodecChangeCapabilities != null)
            DumpObject("Camera.HardwareCapabilities.CodecChangeCapabilities", camera.HardwareCapabilities.CodecChangeCapabilities, 2);
        HardwareSpecificConfiguration hwConfig = camera.GetHardwareConfiguration();
        if (hwConfig != null) DumpObject("Camera.GetHardwareConfiguration()", hwConfig, 1);
        foreach (VideoStream s in streams)
        {
            WriteLog("   Stream usages: " + UsagesOf(camera, s));
            DumpObject("VideoStream " + s.Name, s, 0);
            int i = 0;
            foreach (VideoCompressionConfiguration c in s.VideoCompressions)
            {
                DumpObject("VideoCompressionConfiguration #" + (++i), c, 0);
            }
        }
        if (unit != null)
        {
            DumpObject("VideoUnit", unit, 0);
            object hw = ReadProperty(unit, "HardwareConfiguration");
            if (hw != null) DumpObject("VideoUnit.HardwareConfiguration", hw, 1);
        }
    }

    private void DumpObject(string title, object obj, int depth)
    {
        Type type = obj.GetType();
        WriteLog("   ---- " + title + " (" + type.FullName + ")");
        foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.Name))
        {
            if (p.GetIndexParameters().Length > 0) continue;
            string value;
            try { value = FormatValue(p.GetValue(obj, null)); }
            catch (Exception ex) { value = "<error: " + (ex.InnerException ?? ex).Message + ">"; }
            WriteLog("     " + Mark(p.Name) + p.Name + " : " + p.PropertyType.Name + (p.CanWrite ? " [writable]" : "") + " = " + value);
        }
        foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                     .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))
                     .OrderBy(m => m.Name))
        {
            string args = string.Join(", ", m.GetParameters().Select(a => a.ParameterType.Name + " " + a.Name).ToArray());
            WriteLog("     " + Mark(m.Name) + m.Name + "(" + args + ") : " + m.ReturnType.Name);
        }
    }

    private static string Mark(string name)
    {
        string lower = name.ToLowerInvariant();
        return DiscoverKeywords.Any(k => lower.Contains(k)) ? "** " : "   ";
    }

    private static string FormatValue(object value)
    {
        if (value == null) return "null";
        if (value is string) return "\"" + value + "\"";
        IEnumerable list = value as IEnumerable;
        if (list != null)
        {
            List<string> items = new List<string>();
            foreach (object item in list)
            {
                if (items.Count == 20) { items.Add("..."); break; }
                items.Add(item == null ? "null" : item.ToString());
            }
            return "[" + string.Join(", ", items.ToArray()) + "]";
        }
        return value.ToString();
    }

    // =========================================================================
    // Reflection helpers (the SDK members for some settings are unconfirmed)
    // =========================================================================

    private static PropertyInfo FindProperty(object obj, string name)
    {
        return obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.GetIndexParameters().Length == 0);
    }

    private static object ReadProperty(object obj, string name)
    {
        PropertyInfo p = FindProperty(obj, name);
        if (p == null) return null;
        try { return p.GetValue(obj, null); }
        catch { return null; }
    }

    private static string WriteProperty(object obj, string name, object value)
    {
        PropertyInfo p = FindProperty(obj, name);
        if (p == null) return "property not found";
        if (!p.CanWrite) return "property is read-only";
        try
        {
            Type target = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            p.SetValue(obj, Convert.ChangeType(value, target, CultureInfo.InvariantCulture), null);
            return null;
        }
        catch (Exception ex)
        {
            return (ex.InnerException ?? ex).Message;
        }
    }

    private static string WriteEnumByName(object obj, string[] candidateNames, string wanted)
    {
        foreach (string n in candidateNames)
        {
            PropertyInfo p = FindProperty(obj, n);
            if (p == null || !p.CanWrite || !p.PropertyType.IsEnum) continue;
            string match = Enum.GetNames(p.PropertyType)
                .FirstOrDefault(e => e.IndexOf(wanted.TrimEnd('s'), StringComparison.OrdinalIgnoreCase) >= 0
                                     || (wanted.StartsWith("Image", StringComparison.OrdinalIgnoreCase) && e.IndexOf("Frame", StringComparison.OrdinalIgnoreCase) >= 0));
            if (match == null) return "no enum value like '" + wanted + "' on " + p.Name;
            p.SetValue(obj, Enum.Parse(p.PropertyType, match), null);
            return null;
        }
        return "no key frame unit property found";
    }

    // =========================================================================
    // Logging and small types
    // =========================================================================

    private void WriteLog(string line)
    {
        if (m_log != null)
        {
            m_log.WriteLine(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line);
        }
    }

    private static string NormalizeModeName(string mode)
    {
        if (string.Equals(mode, "Apply", StringComparison.OrdinalIgnoreCase)) return "Apply";
        if (string.Equals(mode, "Discover", StringComparison.OrdinalIgnoreCase)) return "Discover";
        return "DryRun";
    }

    private static string NormalizeMode(string mode)
    {
        if (string.Equals(mode, "Apply", StringComparison.OrdinalIgnoreCase)) return "Apply";
        if (string.Equals(mode, "Discover", StringComparison.OrdinalIgnoreCase)) return "Discover";
        return NormalizeModeName(DefaultMode);
    }

    private class Change
    {
        public readonly string Property;
        public readonly object From;
        public readonly object To;
        public Change(string property, object from, object to) { Property = property; From = from; To = to; }
    }

    public class Resolution
    {
        public readonly int Width;
        public readonly int Height;
        public Resolution(int width, int height) { Width = width; Height = height; }
        public long Pixels { get { return (long)Width * Height; } }
        public override string ToString() { return Width + "x" + Height; }

        public static Resolution Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string[] parts = text.ToLowerInvariant().Split('x');
            int w, h;
            if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out w) && int.TryParse(parts[1].Trim(), out h))
                return new Resolution(w, h);
            return null;
        }
    }

    // ---- Templates (C:\CameraConfig\templates.xml) ---------------------------

    public class CodecEnhancement
    {
        public string Manufacturer, Setting, Value;
    }

    public class BitRateTier
    {
        public long? UpToPixels;
        public int KbitPerSecond;
    }

    public class StreamTemplate
    {
        public string Role, Codec, NetworkSetting, KeyFrameUnit;
        public List<string> Usages = new List<string>();
        public bool ResolutionIsCurrent;
        public Resolution Resolution;
        public int? ImageQuality, FrameRate, KeyFrameInterval;
        public bool? ConstantBitRate;
        public List<BitRateTier> BitRates = new List<BitRateTier>();

        public int? MaxBitRateFor(Resolution res)
        {
            if (BitRates.Count == 0) return null;
            long pixels = res != null ? res.Pixels : 0;
            foreach (BitRateTier tier in BitRates.Where(b => b.UpToPixels.HasValue).OrderBy(b => b.UpToPixels.Value))
            {
                if (pixels <= tier.UpToPixels.Value) return tier.KbitPerSecond;
            }
            BitRateTier open = BitRates.FirstOrDefault(b => !b.UpToPixels.HasValue);
            return open != null ? open.KbitPerSecond : (int?)null;
        }
    }

    public class Template
    {
        public string Flag;
        public List<StreamTemplate> Streams = new List<StreamTemplate>();
        public StreamTemplate GetStream(string role)
        {
            return Streams.FirstOrDefault(s => string.Equals(s.Role, role, StringComparison.OrdinalIgnoreCase));
        }
    }

    public class TemplateSet
    {
        public int? ArchiverCleanupDays;
        public List<CodecEnhancement> Enhancements = new List<CodecEnhancement>();
        public Dictionary<string, Template> Templates = new Dictionary<string, Template>(StringComparer.OrdinalIgnoreCase);

        public static TemplateSet Load(string path)
        {
            XmlDocument doc = new XmlDocument();
            doc.Load(path);
            XmlElement root = doc.DocumentElement;
            TemplateSet set = new TemplateSet();

            XmlElement archiver = root.SelectSingleNode("ArchiverSettings") as XmlElement;
            if (archiver != null) set.ArchiverCleanupDays = ParseInt(archiver.GetAttribute("automaticCleanupDays"));

            foreach (XmlElement e in root.SelectNodes("CodecEnhancements/Enhancement"))
            {
                CodecEnhancement ce = new CodecEnhancement();
                ce.Manufacturer = e.GetAttribute("manufacturer");
                ce.Setting = e.GetAttribute("setting");
                ce.Value = e.GetAttribute("value");
                set.Enhancements.Add(ce);
            }

            List<XmlElement> derived = new List<XmlElement>();
            foreach (XmlElement t in root.SelectNodes("Template"))
            {
                if (t.HasAttribute("basedOn")) { derived.Add(t); continue; }
                Template template = new Template();
                template.Flag = t.GetAttribute("flag");
                foreach (XmlElement s in t.SelectNodes("Stream")) template.Streams.Add(ParseStream(s));
                set.Templates[template.Flag] = template;
            }
            foreach (XmlElement t in derived)
            {
                Template baseTemplate;
                if (set.Templates.TryGetValue(t.GetAttribute("basedOn"), out baseTemplate))
                {
                    Template template = new Template();
                    template.Flag = t.GetAttribute("flag");
                    template.Streams = baseTemplate.Streams;
                    set.Templates[template.Flag] = template;
                }
            }
            return set;
        }

        private static StreamTemplate ParseStream(XmlElement s)
        {
            StreamTemplate st = new StreamTemplate();
            st.Role = s.GetAttribute("role");
            st.Codec = s.GetAttribute("codec");
            foreach (XmlElement u in s.SelectNodes("Usage")) st.Usages.Add(u.InnerText.Trim());

            string res = Text(s, "Resolution");
            if (string.Equals(res, "current", StringComparison.OrdinalIgnoreCase)) st.ResolutionIsCurrent = true;
            else st.Resolution = Resolution.Parse(res);

            st.ImageQuality = ParseInt(Text(s, "ImageQualityPercent"));
            st.FrameRate = ParseInt(Text(s, "FrameRate"));
            st.KeyFrameInterval = ParseInt(Text(s, "KeyFrameInterval"));
            XmlElement kfi = s.SelectSingleNode("KeyFrameInterval") as XmlElement;
            if (kfi != null && kfi.HasAttribute("unit")) st.KeyFrameUnit = kfi.GetAttribute("unit");
            string cbr = Text(s, "ConstantBitRate");
            if (!string.IsNullOrEmpty(cbr)) st.ConstantBitRate = string.Equals(cbr, "true", StringComparison.OrdinalIgnoreCase);
            st.NetworkSetting = Text(s, "NetworkSetting");

            foreach (XmlElement b in s.SelectNodes("MaxBitRate"))
            {
                int? kbps = ParseInt(b.InnerText);
                if (!kbps.HasValue) continue;
                BitRateTier tier = new BitRateTier();
                tier.KbitPerSecond = kbps.Value;
                if (b.HasAttribute("upToPixels")) tier.UpToPixels = long.Parse(b.GetAttribute("upToPixels"), CultureInfo.InvariantCulture);
                st.BitRates.Add(tier);
            }
            return st;
        }

        private static string Text(XmlElement parent, string child)
        {
            XmlNode n = parent.SelectSingleNode(child);
            return n == null ? null : n.InnerText.Trim();
        }

        private static int? ParseInt(string text)
        {
            int v;
            return int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : (int?)null;
        }
    }
}
