// Camera configuration macro for Genetec Security Center 5.13
//
// Reads CameraTemplateBatch XML files from C:\CameraConfig\, looks up each camera
// in Security Center, works out the target settings from the camera's template
// flag (C:\CameraConfig\templates.xml), and logs or applies the changes.
//
// Normal use: just run the macro. With the Mode parameter left empty it runs Apply:
// it checks each listed camera first (stream settings readable, Macro_PreserveSettings),
// then brings it to the standard, reads every change back and logs the result.
//
// Optional Mode parameter, only for troubleshooting:
//   DryRun   - changes nothing. Logs current vs target for every setting.
//   Discover - changes nothing. Logs each matched camera's streams, codecs,
//              supported resolutions, network settings and WiseStream.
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
using Genetec.Sdk.Entities.CustomFields;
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

    // Mode used when the Mode parameter is empty: "Apply", "DryRun" or "Discover".
    private const string DefaultMode = "Apply";

    // Skip a camera when its video unit's IP doesn't match the IP in the XML.
    private static readonly bool RequireIpMatch = true;

    // Resolutions are picked from each stream's supported list (reported by the camera's driver):
    // primary = highest supported, secondary = closest to the template value (at or below it if possible).
    // If a stream reports no list, its resolution is left unchanged.

    // Change stream codecs (e.g. H.265 -> H.264) in Apply mode.
    private static readonly bool ApplyCodecChanges = true;

    // Change WiseStream (Hanwha) / ZipStream (Axis) in Apply mode.
    private static readonly bool ApplyCodecEnhancements = true;

    // Hanwha: also turn WiseStream III on when the camera supports it.
    private static readonly bool EnableWiseStreamIII = true;

    // Seconds to wait after a codec/WiseStream change before setting stream usage and
    // stream settings on the same camera (the unit reconfigures after a codec change).
    private static readonly int HardwareSettleSeconds = 10;

    // Change per-stream video settings (resolution, frame rate, quality, bit rate, key frame, CBR) in Apply mode.
    private static readonly bool ApplyStreamSettings = true;

    // Change which stream is used for Live / Recording / Remote / High and Low resolution.
    private static readonly bool ApplyStreamUsage = true;

    // Always use Variable Bit Rate (VBR) on streams that support it; streams without VBR are logged.
    private static readonly bool AlwaysUseVariableBitRate = true;

    // Camera custom field (boolean) that protects a camera: when true, the macro changes nothing
    // on that camera even if the XML lists it. Created on Camera entities if it doesn't exist.
    private const string PreserveFieldName = "Macro_PreserveSettings";

    // Change each stream's network setting (e.g. RTSP over TCP).
    private static readonly bool ApplyNetworkSetting = true;

    // The standard gives a MAXIMUM bit rate. true = also set the stream's bit rate to that value;
    // false = only set the maximum allowed bit rate.
    private static readonly bool AlsoSetTargetBitRate = true;

    // Discover mode: also dump every SDK property and method (long log). false = summary only.
    private static readonly bool DiscoverFullDump = false;

    // Discover mode marks SDK members whose names contain any of these words with "**".
    private static readonly string[] DiscoverKeywords = { "resolution", "wise", "zip", "codec", "compression", "rtsp", "tcp", "transport", "network", "bitrate", "cbr", "vbr", "constant", "keyframe", "enhancement", "capabilit", "supported" };

    // #########################################################################
    // ##  END OF SETTINGS                                                     ##
    // #########################################################################

    // Macro parameter (set in Config Tool): Discover, DryRun or Apply. Empty = DefaultMode.
    public string Mode { get; set; }

    private StreamWriter m_log;
    private string m_mode;
    private CustomField m_preserveField;
    private ICustomFieldService m_customFields;
    private int m_planned, m_changed, m_unchanged, m_failed, m_skipped;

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
            if (m_mode == "Apply")
                WriteLog(string.Format("Done. Changes applied: {0}  Not accepted: {1}  Skipped: {2}  Already OK: {3} section(s)",
                    m_changed, m_failed, m_skipped, m_unchanged));
            else if (m_mode == "DryRun")
                WriteLog(string.Format("Done (dry run, nothing changed). Changes planned: {0}  Skipped: {1}  Already OK: {2} section(s)",
                    m_planned, m_skipped, m_unchanged));
            else
                WriteLog("Done (discover, nothing changed).");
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
        m_preserveField = EnsurePreserveField();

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

            if (IsPreserved(camera))
            {
                WriteLog("   " + PreserveFieldName + " is true on this camera. No changes made.");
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

    // ---- Macro_PreserveSettings custom field ---------------------------------
    // API as in Genetec's DAP CustomFieldSample (SystemConfiguration.CustomFieldService).

    private CustomField EnsurePreserveField()
    {
        try
        {
            SystemConfiguration config = (SystemConfiguration)Sdk.GetEntity(SystemConfiguration.SystemConfigurationGuid);
            m_customFields = config.CustomFieldService;

            CustomField field = m_customFields.CustomFields.FirstOrDefault(cf =>
                cf.EntityType == EntityType.Camera && string.Equals(cf.Name, PreserveFieldName, StringComparison.OrdinalIgnoreCase));
            if (field != null)
            {
                return field;
            }

            string boolName = Enum.GetNames(typeof(CustomFieldValueType)).FirstOrDefault(n => n.IndexOf("Bool", StringComparison.OrdinalIgnoreCase) >= 0);
            if (boolName == null)
            {
                WriteLog("WARNING: no boolean custom field type found; " + PreserveFieldName + " not created. Every listed camera will be processed.");
                return null;
            }

            field = m_customFields.CreateCustomFieldBuilder()
                .SetEntityType(EntityType.Camera)
                .SetName(PreserveFieldName)
                .SetValueType((CustomFieldValueType)Enum.Parse(typeof(CustomFieldValueType), boolName))
                .SetDefaultValue(false)
                .Build();

            // Run the async call on the thread pool so it can't deadlock the macro thread.
            ICustomFieldService service = m_customFields;
            CustomField toAdd = field;
            if (!System.Threading.Tasks.Task.Run(() => service.AddCustomFieldAsync(toAdd)).Wait(TimeSpan.FromSeconds(60)))
            {
                WriteLog("WARNING: creating custom field " + PreserveFieldName + " timed out.");
            }
            else
            {
                WriteLog("Created camera custom field " + PreserveFieldName + " (boolean, default false). This is a one-time change, made in any mode.");
            }
            return field;
        }
        catch (Exception ex)
        {
            WriteLog("WARNING: could not read or create custom field " + PreserveFieldName + ": " + (ex.InnerException ?? ex).Message
                     + ". Cameras can't be protected this run, so nothing will be changed.");
            m_preserveFieldBroken = true;
            return null;
        }
    }

    private bool m_preserveFieldBroken;

    private bool IsPreserved(Camera camera)
    {
        if (m_preserveFieldBroken)
        {
            return true;   // safer to change nothing than to ignore a protection we couldn't read
        }
        if (m_preserveField == null || m_customFields == null)
        {
            return false;
        }
        object value;
        try { value = m_customFields.GetValue(m_preserveField, camera.Guid); }
        catch (Exception ex)
        {
            WriteLog("   Could not read " + PreserveFieldName + " (" + ex.Message + "). Camera skipped to be safe.");
            return true;
        }
        if (value is bool) return (bool)value;
        string text = value == null ? "" : value.ToString().Trim();
        return text.Equals("true", StringComparison.OrdinalIgnoreCase) || text == "1";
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
    //
    // SDK calls below were confirmed on Alec's 5.13 system by the Discover run
    // (VideoStream.SetFrameRate/SetBitRate/SetMaximumAllowedBitRate/SetConstantBitRate/
    // SetKeyFrameInterval/SetResolution, Camera.SetStreamUsage, Camera.SetHardwareConfiguration,
    // VideoStream.PreferredConnectionType) and by Genetec's documentation
    // (VideoCompressionCapabilities.SupportedResolutions).
    // =========================================================================

    // One planned change: what it is, from/to for the log, how to apply it, how to verify it.
    private class Op
    {
        public string What;
        public string From;
        public string To;
        public System.Action Apply;
        public Func<bool> Check;
        public Func<string> Now;   // optional: current value after Apply, for the log
    }

    private void ProcessCamera(Camera camera, Template template, TemplateSet templates)
    {
        VideoUnit unit = GetUnit(camera);
        string manufacturer = unit != null ? unit.Manufacturer : "";
        WriteLog("   Unit: " + (unit != null ? unit.Name : "(none)") + ", " + manufacturer + " " + (unit != null ? unit.Model : ""));

        if (m_mode == "Discover")
        {
            Discover(camera, unit);
            return;
        }

        StreamTemplate primaryT = template.GetStream("Primary");
        StreamTemplate secondaryT = template.GetStream("Secondary");

        // 1. Hardware settings first (codec per hardware stream, WiseStream/ZipStream),
        //    because the codec decides which stream entities are active.
        // Pre-check (what Discover used to be needed for): make sure Security Center can read the
        // video settings of the streams the standard uses before changing anything on this camera.
        List<VideoStream> before = GetAllStreams(camera);
        List<string> unreadable = new List<string>();
        foreach (StreamTemplate st in new[] { primaryT, secondaryT })
        {
            if (st == null) continue;
            VideoStream vs = FindStream(before, st);
            if (vs == null) continue;
            try { vs.VideoCompressions.ToList(); }
            catch (Exception ex) { unreadable.Add(vs.Name + " (" + (ex.InnerException ?? ex).Message + ")"); }
        }
        if (unreadable.Count > 0)
        {
            WriteLog("   Pre-check FAILED: Security Center can't read the video settings of " + string.Join(", ", unreadable.ToArray()) + ".");
            WriteLog("   Nothing changed on this camera. Open its Video tab in Config Tool, re-save those streams, then run the macro again.");
            m_failed++;
            return;
        }

        List<Op> hardwareOps = PlanHardware(camera, manufacturer, templates, primaryT);
        RunOps("Hardware", hardwareOps);

        // After a codec change the unit reconfigures and the active stream entities change,
        // so give it a moment, then carry on with usage and settings in this same run.
        if (hardwareOps.Count > 0 && m_mode == "Apply" && HardwareSettleSeconds > 0)
        {
            WriteLog("   Waiting " + HardwareSettleSeconds + " s for the unit to apply the hardware change...");
            System.Threading.Thread.Sleep(HardwareSettleSeconds * 1000);
            WriteLog("   Hardware now reports: " + DescribeHardware(camera));
        }
        camera = (Sdk.GetEntity(camera.Guid) as Camera) ?? camera;

        // 2. Find the streams the standard names ("H.264 - 1", "H.264 - 2").
        List<VideoStream> all = GetAllStreams(camera);
        VideoStream primary = primaryT != null ? FindStream(all, primaryT) : null;
        VideoStream secondary = secondaryT != null ? FindStream(all, secondaryT) : null;
        if (primaryT != null && primary == null)
            WriteLog("   Primary stream '" + primaryT.StreamName + "' not found. Streams on this camera: " + StreamNames(all));
        if (secondaryT != null && secondary == null)
            WriteLog("   Secondary stream '" + secondaryT.StreamName + "' not found. Streams on this camera: " + StreamNames(all));

        // 3. Stream usage (which stream is used for Live, Recording, ...).
        List<Op> usageOps = new List<Op>();
        if (primary != null) PlanUsages(camera, primary, primaryT, usageOps);
        if (secondary != null) PlanUsages(camera, secondary, secondaryT, usageOps);
        RunOps("Stream usage", usageOps);

        // 4. Per-stream video settings.
        if (primary != null) ProcessStream("Primary", primary, primaryT);
        if (secondary != null) ProcessStream("Secondary", secondary, secondaryT);
    }

    // One stream at a time, so a stream Security Center can't read doesn't stop the other one.
    private void ProcessStream(string role, VideoStream stream, StreamTemplate t)
    {
        try
        {
            RunOps(role + " " + stream.Name, PlanStream(stream, t));
        }
        catch (Exception ex)
        {
            WriteLog("   " + role + " " + stream.Name + ": FAILED, Security Center could not read this stream's video settings: "
                     + (ex.InnerException ?? ex).Message);
            WriteLog("     Open this camera's Video tab in Config Tool, re-save this stream's settings, then run the macro again.");
            m_failed++;
        }
    }

    // Logs the plan; in Apply mode runs it in one transaction and verifies each change.
    private void RunOps(string title, List<Op> ops)
    {
        if (ops.Count == 0)
        {
            WriteLog("   " + title + ": already matches the standard.");
            m_unchanged++;
            return;
        }
        WriteLog("   " + title + ":");
        foreach (Op op in ops)
        {
            WriteLog("     " + op.What + ": " + op.From + " -> " + op.To);
        }
        if (m_mode != "Apply")
        {
            m_planned += ops.Count;
            return;
        }

        try
        {
            Sdk.TransactionManager.ExecuteTransaction(delegate
            {
                foreach (Op op in ops) op.Apply();
            });
        }
        catch (Exception ex)
        {
            WriteLog("     FAILED to write: " + (ex.InnerException ?? ex).Message);
            m_failed += ops.Count;
            return;
        }

        foreach (Op op in ops)
        {
            bool ok;
            try { ok = op.Check(); }
            catch { ok = false; }
            if (ok) { m_changed++; }
            else
            {
                m_failed++;
                string now = null;
                try { if (op.Now != null) now = op.Now(); } catch { }
                WriteLog("     NOT ACCEPTED: " + op.What + " (wanted " + op.To + (now != null ? ", Security Center now reports " + now : "") + ")");
            }
        }
        WriteLog("     Applied " + ops.Count + " change(s).");
    }

    // ---- Streams --------------------------------------------------------------

    private List<VideoStream> GetAllStreams(Camera camera)
    {
        List<VideoStream> result = new List<VideoStream>();
        foreach (Guid g in camera.Streams)
        {
            VideoStream s = Sdk.GetEntity(g) as VideoStream;
            if (s != null) result.Add(s);
        }
        return result;
    }

    private VideoStream FindStream(List<VideoStream> streams, StreamTemplate t)
    {
        return streams.FirstOrDefault(s => string.Equals((s.Name ?? "").Trim(), t.StreamName, StringComparison.OrdinalIgnoreCase));
    }

    private static string StreamNames(List<VideoStream> streams)
    {
        return string.Join(", ", streams.Select(s => s.Name).ToArray());
    }

    private VideoStream Fresh(VideoStream stream)
    {
        return (Sdk.GetEntity(stream.Guid) as VideoStream) ?? stream;
    }

    private static VideoCompressionConfiguration ConfigFor(VideoStream stream, Guid schedule)
    {
        return stream.VideoCompressions.FirstOrDefault(v => v.Schedule == schedule);
    }

    // ---- Stream usage ---------------------------------------------------------

    private static string UsageEnumName(string templateUsage)
    {
        string u = templateUsage.Replace(" ", "").ToLowerInvariant();
        if (u == "recording") return "Archiving";
        if (u == "highresolution") return "HighQuality";
        if (u == "lowresolution") return "LowQuality";
        if (u == "live") return "Live";
        if (u == "remote") return "Remote";
        return templateUsage;
    }

    private void PlanUsages(Camera camera, VideoStream stream, StreamTemplate t, List<Op> ops)
    {
        if (!ApplyStreamUsage) return;
        MethodInfo setUsage = camera.GetType().GetMethod("SetStreamUsage");
        if (setUsage == null || setUsage.GetParameters().Length != 2)
        {
            WriteLog("   Stream usage: Camera.SetStreamUsage not found. Skipped.");
            m_skipped++;
            return;
        }
        Type usageType = setUsage.GetParameters()[0].ParameterType;

        foreach (string templateUsage in t.Usages)
        {
            string enumName = UsageEnumName(templateUsage);
            object usageValue;
            try { usageValue = Enum.Parse(usageType, enumName, true); }
            catch { WriteLog("   Stream usage '" + templateUsage + "' has no SDK equivalent. Skipped."); m_skipped++; continue; }

            VideoStreamUsage current = camera.StreamUsages.FirstOrDefault(u => string.Equals(u.Usage.ToString(), usageValue.ToString(), StringComparison.OrdinalIgnoreCase));
            if (current != null && current.Stream == stream.Guid) continue;

            string currentName = "(none)";
            if (current != null)
            {
                Entity cs = Sdk.GetEntity(current.Stream);
                currentName = cs != null ? cs.Name : current.Stream.ToString();
            }

            Camera cam = camera;
            Guid streamGuid = stream.Guid;
            object value = usageValue;
            string usageName = usageValue.ToString();
            ops.Add(new Op
            {
                What = usageName,
                From = currentName,
                To = stream.Name,
                Apply = delegate { setUsage.Invoke(cam, new object[] { value, streamGuid }); },
                Check = delegate
                {
                    Camera fresh = (Sdk.GetEntity(cam.Guid) as Camera) ?? cam;
                    return fresh.StreamUsages.Any(u => u.Stream == streamGuid && u.Usage.ToString() == usageName);
                }
            });
        }
    }

    // ---- Per-stream video settings ---------------------------------------------

    private List<Op> PlanStream(VideoStream stream, StreamTemplate t)
    {
        List<Op> ops = new List<Op>();
        if (!ApplyStreamSettings) return ops;

        List<VideoCompressionConfiguration> configs = stream.VideoCompressions.ToList();
        if (configs.Count == 0)
        {
            WriteLog("   " + stream.Name + ": no video configuration. Skipped.");
            m_skipped++;
            return ops;
        }

        // Supported resolutions for this stream (documented: VideoCompressionCapabilities.SupportedResolutions).
        var supported = GetSupportedResolutions(stream);
        WriteLog("   " + stream.Name + " supported resolutions: " +
                 (supported.Count > 0 ? string.Join(", ", supported.Select(r => r.Width + "x" + r.Height).ToArray()) : "(none reported)"));

        // Network setting (stream level).
        if (ApplyNetworkSetting && !string.IsNullOrEmpty(t.NetworkSetting))
        {
            AddConnectionTypeOp(stream, t.NetworkSetting, ops);
        }

        foreach (VideoCompressionConfiguration c in configs)
        {
            Guid schedule = c.Schedule;
            string prefix = configs.Count > 1 ? "[schedule " + schedule + "] " : "";
            VideoStream s = stream;

            // Resolution: pick from the supported list (closest match), primary = highest.
            if (supported.Count > 0)
            {
                var target = t.ResolutionIsCurrent
                    ? supported.OrderByDescending(r => (long)r.Width * r.Height).First()
                    : (t.Resolution != null ? Closest(supported, t.Resolution) : null);
                if (target != null && (target.Width != c.ResolutionX || target.Height != c.ResolutionY))
                {
                    var res = target;
                    int w = res.Width, h = res.Height;
                    ops.Add(new Op
                    {
                        What = prefix + "Resolution",
                        From = c.ResolutionX + "x" + c.ResolutionY,
                        To = w + "x" + h,
                        Apply = delegate { s.SetResolution(schedule, res); },
                        Check = delegate { VideoCompressionConfiguration a = ConfigFor(Fresh(s), schedule); return a != null && a.ResolutionX == w && a.ResolutionY == h; }
                    });
                }
            }
            else if (t.Resolution != null && (t.Resolution.Width != c.ResolutionX || t.Resolution.Height != c.ResolutionY))
            {
                WriteLog("   " + prefix + "Resolution: target " + t.Resolution + " but this stream reports no supported list. Left at " + c.ResolutionX + "x" + c.ResolutionY + ".");
                m_skipped++;
            }

            // Constant bit rate. The per-schedule setting shows up as VariableBitRate on the
            // compression configuration (VideoStream.ConstantBitRate didn't change after
            // SetConstantBitRate in the first Apply run, so it isn't used to compare).
            bool? wantCbr = AlwaysUseVariableBitRate ? false : t.ConstantBitRate;
            string vbrUnavailable = (wantCbr == false) ? VbrUnavailableReason(s, c) : null;
            if (vbrUnavailable != null)
            {
                WriteLog("   " + prefix + s.Name + ": VBR not available (" + vbrUnavailable + "). Bit rate mode left as is.");
                m_skipped++;
            }
            else if (wantCbr.HasValue)
            {
                bool cbr = wantCbr.Value;
                bool? currentCbr = IsCbr(c, s);
                if (currentCbr != cbr)
                {
                    ops.Add(new Op
                    {
                        What = prefix + "Bit rate mode",
                        From = currentCbr.HasValue ? (currentCbr.Value ? "CBR" : "VBR") : "(not reported)",
                        To = cbr ? "CBR" : "VBR",
                        Apply = delegate
                        {
                            s.SetConstantBitRate(schedule, cbr);
                        },
                        Check = delegate { VideoCompressionConfiguration a = ConfigFor(Fresh(s), schedule); return a != null && IsCbr(a, Fresh(s)) == cbr; },
                        Now = delegate { VideoCompressionConfiguration a = ConfigFor(Fresh(s), schedule); return "VariableBitRate=" + ReadProperty(a, "VariableBitRate") + ", stream ConstantBitRate=" + Fresh(s).ConstantBitRate; }
                    });
                }
            }

            if (t.FrameRate.HasValue && c.FrameRate != t.FrameRate.Value)
            {
                int fps = t.FrameRate.Value;
                ops.Add(new Op
                {
                    What = prefix + "Frame rate",
                    From = c.FrameRate + " fps",
                    To = fps + " fps",
                    Apply = delegate { s.SetFrameRate(schedule, fps); },
                    Check = delegate { VideoCompressionConfiguration a = ConfigFor(Fresh(s), schedule); return a != null && a.FrameRate == fps; }
                });
            }

            // Bit rate tier uses the resolution the stream ends up at.
            Resolution finalRes = new Resolution(c.ResolutionX, c.ResolutionY);
            Op resOp = ops.FirstOrDefault(o => o.What == prefix + "Resolution");
            if (resOp != null) finalRes = Resolution.Parse(resOp.To);
            int? kbps = t.MaxBitRateFor(finalRes);
            if (kbps.HasValue)
            {
                int max = kbps.Value;
                // MaximumAllowedBitRate only exists on some codec configurations (H.264 yes, H.265 no),
                // so it is read by name.
                int? currentMax = ReadInt(c, "MaximumAllowedBitRate");
                if (currentMax != max)
                {
                    ops.Add(new Op
                    {
                        What = prefix + "Maximum bit rate",
                        From = currentMax.HasValue ? currentMax + " kbit/s" : "(not reported)",
                        To = max + " kbit/s",
                        Apply = delegate
                        {
                            s.SetMaximumAllowedBitRate(schedule, max);
                        },
                        Now = delegate { return ReadInt(ConfigFor(Fresh(s), schedule), "MaximumAllowedBitRate") + " kbit/s"; },
                        Check = delegate
                        {
                            VideoCompressionConfiguration a = ConfigFor(Fresh(s), schedule);
                            if (a == null) return false;
                            int? now = ReadInt(a, "MaximumAllowedBitRate");
                            return !now.HasValue || now.Value == max;   // can't verify when the codec doesn't report it
                        }
                    });
                }
                if (AlsoSetTargetBitRate && c.BitRate != max)
                {
                    ops.Add(new Op
                    {
                        What = prefix + "Bit rate",
                        From = c.BitRate + " kbit/s",
                        To = max + " kbit/s",
                        Apply = delegate { s.SetBitRate(schedule, max); },
                        Check = delegate { VideoCompressionConfiguration a = ConfigFor(Fresh(s), schedule); return a != null && a.BitRate == max; }
                    });
                }
            }

            // Key frame interval with its unit (Images / Seconds).
            if (t.KeyFrameInterval.HasValue)
            {
                int kfi = t.KeyFrameInterval.Value;
                string unit = string.IsNullOrEmpty(t.KeyFrameUnit) ? c.KeyframeIntervalMeasure.ToString() : t.KeyFrameUnit;
                if (c.KeyframeInterval != kfi || !string.Equals(c.KeyframeIntervalMeasure.ToString(), unit, StringComparison.OrdinalIgnoreCase))
                {
                    MethodInfo setKfi = s.GetType().GetMethods().FirstOrDefault(m => m.Name == "SetKeyFrameInterval" && m.GetParameters().Length == 3);
                    if (setKfi == null)
                    {
                        WriteLog("   " + prefix + "Key frame interval: SetKeyFrameInterval not found. Skipped.");
                        m_skipped++;
                    }
                    else
                    {
                        object measure = Enum.Parse(setKfi.GetParameters()[2].ParameterType, unit, true);
                        ops.Add(new Op
                        {
                            What = prefix + "Key frame interval",
                            From = c.KeyframeInterval + " " + c.KeyframeIntervalMeasure,
                            To = kfi + " " + measure,
                            Apply = delegate { setKfi.Invoke(s, new object[] { schedule, kfi, measure }); },
                            Check = delegate
                            {
                                VideoCompressionConfiguration a = ConfigFor(Fresh(s), schedule);
                                return a != null && a.KeyframeInterval == kfi && a.KeyframeIntervalMeasure.ToString() == measure.ToString();
                            }
                        });
                    }
                }
            }

            // Image quality: the SDK has no Set method for it. Writing the property directly
            // corrupted a stream's stored settings on Alec's system, so it is only reported.
            if (t.ImageQuality.HasValue && c.ImageQuality != t.ImageQuality.Value)
            {
                WriteLog("   " + prefix + s.Name + ": image quality is " + c.ImageQuality + " %, standard says " + t.ImageQuality.Value
                         + " %. The SDK can't set it; set it in Config Tool.");
                m_skipped++;
            }
        }
        return ops;
    }

    // Why VBR can't be used on this stream, or null if it can (as far as the SDK reports).
    private static string VbrUnavailableReason(VideoStream s, VideoCompressionConfiguration c)
    {
        if (FindProperty(c, "VariableBitRate") == null) return "the stream's codec has no VBR setting";
        object caps = ReadProperty(s, "VideoCompressionCapabilities");
        if (caps != null)
        {
            foreach (PropertyInfo p in caps.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                string n = p.Name.ToLowerInvariant();
                if (p.PropertyType == typeof(bool) && (n.Contains("variablebitrate") || n.Contains("vbr")))
                {
                    object v = p.GetValue(caps, null);
                    if (v is bool && !(bool)v) return "camera reports " + p.Name + " = false";
                }
            }
        }
        return null;
    }

    // true = constant bit rate. Uses the configuration's VariableBitRate when it exists.
    private static bool? IsCbr(VideoCompressionConfiguration c, VideoStream s)
    {
        object vbr = ReadProperty(c, "VariableBitRate");
        if (vbr is bool) return !(bool)vbr;
        return s.ConstantBitRate;
    }

    private void AddConnectionTypeOp(VideoStream stream, string wanted, List<Op> ops)
    {
        PropertyInfo pref = FindProperty(stream, "PreferredConnectionType");
        object supported = ReadProperty(stream, "SupportedConnectionTypes");
        if (pref == null || !pref.CanWrite || !pref.PropertyType.IsEnum)
        {
            WriteLog("   " + stream.Name + ": network setting not exposed. Skipped.");
            m_skipped++;
            return;
        }
        string key = wanted.Replace(" ", "").ToLowerInvariant().Replace("rtspover", "rtspstreamover");
        string name = Enum.GetNames(pref.PropertyType).FirstOrDefault(n => n.ToLowerInvariant() == key);
        if (name == null)
        {
            WriteLog("   " + stream.Name + ": no network option '" + wanted + "' (options: " + string.Join(", ", Enum.GetNames(pref.PropertyType)) + "). Skipped.");
            m_skipped++;
            return;
        }
        object target = Enum.Parse(pref.PropertyType, name);
        if (supported != null && supported.ToString().IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0)
        {
            WriteLog("   " + stream.Name + ": camera doesn't support " + name + " (supports " + supported + "). Skipped.");
            m_skipped++;
            return;
        }
        object current = pref.GetValue(stream, null);
        if (Equals(current, target)) return;
        VideoStream s = stream;
        ops.Add(new Op
        {
            What = "Network setting",
            From = current.ToString(),
            To = target.ToString(),
            Apply = delegate { pref.SetValue(s, target, null); },
            Check = delegate { return Equals(pref.GetValue(Fresh(s), null), target); }
        });
    }

    // Supported resolutions of a stream, as reported by its driver.
    private List<StreamSupportedResolution> GetSupportedResolutions(VideoStream stream)
    {
        List<StreamSupportedResolution> list = new List<StreamSupportedResolution>();
        try
        {
            VideoCompressionCapabilities caps = stream.VideoCompressionCapabilities;
            if (caps != null && caps.SupportedResolutions != null)
            {
                list.AddRange(caps.SupportedResolutions.Where(r => r != null && r.Width > 0 && r.Height > 0));
            }
        }
        catch (Exception ex)
        {
            WriteLog("   " + stream.Name + ": could not read supported resolutions: " + ex.Message);
        }
        return list;
    }

    // Closest supported resolution to the target: prefer at or below the target's pixel count,
    // then the smallest one above it.
    private static StreamSupportedResolution Closest(List<StreamSupportedResolution> supported, Resolution target)
    {
        StreamSupportedResolution exact = supported.FirstOrDefault(r => r.Width == target.Width && r.Height == target.Height);
        if (exact != null) return exact;
        StreamSupportedResolution below = supported.Where(r => (long)r.Width * r.Height <= target.Pixels)
            .OrderByDescending(r => (long)r.Width * r.Height).FirstOrDefault();
        if (below != null) return below;
        return supported.OrderBy(r => (long)r.Width * r.Height).FirstOrDefault();
    }

    // ---- Hardware: codec per hardware stream, WiseStream (Hanwha), ZipStream (Axis) ----

    private List<Op> PlanHardware(Camera camera, string manufacturer, TemplateSet templates, StreamTemplate primaryT)
    {
        List<Op> ops = new List<Op>();
        HardwareSpecificConfiguration config = camera.GetHardwareConfiguration();
        HardwareSpecificCapabilities caps = camera.HardwareCapabilities;
        if (config == null) return ops;

        bool anyChange = false;
        List<string> notes = new List<string>();

        // Codec: H.264 on every hardware stream that offers it, within the camera's H.264 stream limit.
        string targetCodec = primaryT != null ? primaryT.Codec : null;
        object[] codecTargets = null;
        if (ApplyCodecChanges && !string.IsNullOrEmpty(targetCodec) && config.CodecConfig != null && config.CodecConfig.Length > 0)
        {
            Array codecs = config.CodecConfig;
            codecTargets = new object[codecs.Length];
            IList byStream = caps != null && caps.CodecChangeCapabilities != null ? caps.CodecChangeCapabilities.CodecCapabilitiesByStream as IList : null;
            bool codecChangeSupported = caps != null && caps.CodecChangeCapabilities != null && caps.CodecChangeCapabilities.IsCodecChangeSupported;
            int limit = int.MaxValue;
            if (caps != null && caps.CodecChangeCapabilities != null && caps.CodecChangeCapabilities.CodecCapabilities != null)
            {
                foreach (DictionaryEntry kv in (IDictionary)caps.CodecChangeCapabilities.CodecCapabilities)
                {
                    if (CodecMatches(kv.Key, targetCodec)) limit = Convert.ToInt32(kv.Value, CultureInfo.InvariantCulture);
                }
            }
            int count = 0;
            for (int i = 0; i < codecs.Length; i++) if (CodecMatches(codecs.GetValue(i), targetCodec)) count++;

            for (int i = 0; i < codecs.Length; i++)
            {
                object current = codecs.GetValue(i);
                if (CodecMatches(current, targetCodec)) continue;
                object option = null;
                if (codecChangeSupported && byStream != null && i < byStream.Count && byStream[i] is IEnumerable)
                {
                    foreach (object o in (IEnumerable)byStream[i]) if (CodecMatches(o, targetCodec)) { option = o; break; }
                }
                if (option == null)
                {
                    notes.Add("hardware stream " + (i + 1) + " stays " + current + " (" + targetCodec + " not offered)");
                    continue;
                }
                if (count >= limit)
                {
                    notes.Add("hardware stream " + (i + 1) + " stays " + current + " (camera allows at most " + limit + " " + targetCodec + " streams)");
                    continue;
                }
                count++;
                codecTargets[i] = option;
                anyChange = true;
                int index = i;
                object from = current, to = option;
                ops.Add(new Op
                {
                    What = "Hardware stream " + (i + 1) + " codec",
                    From = from.ToString(),
                    To = to.ToString(),
                    Apply = delegate { },   // applied together below
                    Check = delegate
                    {
                        HardwareSpecificConfiguration a = camera.GetHardwareConfiguration();
                        return a != null && a.CodecConfig != null && index < a.CodecConfig.Length && Equals(a.CodecConfig.GetValue(index), to);
                    }
                });
            }
        }
        foreach (string n in notes) WriteLog("   Codec: " + n);

        // WiseStream: Hanwha only, Medium whenever supported.
        CodecEnhancement wise = FindEnhancement(templates, "WiseStream");
        object wiseTarget = null;
        bool enableWise3 = false;
        if (ApplyCodecEnhancements && wise != null && IsManufacturer(manufacturer, wise.Manufacturer))
        {
            HanwhaCameraCapabilities hc = caps as HanwhaCameraCapabilities;
            HanwhaCameraConfiguration hw = config as HanwhaCameraConfiguration;
            if (hc == null || hw == null || !hc.WiseStreamSupported)
            {
                WriteLog("   WiseStream: not supported by this camera.");
            }
            else
            {
                string name = Enum.GetNames(hw.WiseStreamMode.GetType()).FirstOrDefault(n => n.IndexOf(wise.Value, StringComparison.OrdinalIgnoreCase) >= 0);
                if (name == null) WriteLog("   WiseStream: no '" + wise.Value + "' option. Skipped.");
                else
                {
                    wiseTarget = Enum.Parse(hw.WiseStreamMode.GetType(), name);
                    if (!Equals(hw.WiseStreamMode, wiseTarget))
                    {
                        anyChange = true;
                        object to = wiseTarget;
                        ops.Add(new Op
                        {
                            What = "WiseStream",
                            From = hw.WiseStreamMode.ToString(),
                            To = to.ToString(),
                            Apply = delegate { },
                            Check = delegate { HanwhaCameraConfiguration a = camera.GetHardwareConfiguration() as HanwhaCameraConfiguration; return a != null && Equals(a.WiseStreamMode, to); }
                        });
                    }
                    else wiseTarget = null;
                }

                // "Turn it on": enable WiseStream III when the camera supports it.
                if (EnableWiseStreamIII && hc.WiseStreamIIISupported && !hw.WiseStreamIIIEnabled)
                {
                    enableWise3 = true;
                    anyChange = true;
                    ops.Add(new Op
                    {
                        What = "WiseStream III",
                        From = "Off",
                        To = "On",
                        Apply = delegate { },
                        Check = delegate { HanwhaCameraConfiguration a = camera.GetHardwareConfiguration() as HanwhaCameraConfiguration; return a != null && a.WiseStreamIIIEnabled; }
                    });
                }
                else if (EnableWiseStreamIII && !hc.WiseStreamIIISupported)
                {
                    WriteLog("   WiseStream III: not supported by this camera (WiseStream mode is still set).");
                }
            }
        }

        // ZipStream: Axis only, if the SDK exposes it.
        CodecEnhancement zip = FindEnhancement(templates, "ZipStream");
        PropertyInfo zipProp = null;
        object zipTarget = null;
        if (ApplyCodecEnhancements && zip != null && IsManufacturer(manufacturer, zip.Manufacturer))
        {
            zipProp = config.GetType().GetProperties().FirstOrDefault(p => p.Name.IndexOf("ZipStream", StringComparison.OrdinalIgnoreCase) >= 0 && p.PropertyType.IsEnum && p.CanWrite);
            if (zipProp == null) WriteLog("   ZipStream: not exposed by the SDK for this camera. Skipped.");
            else
            {
                string name = Enum.GetNames(zipProp.PropertyType).FirstOrDefault(n => n.IndexOf(zip.Value, StringComparison.OrdinalIgnoreCase) >= 0);
                object current = zipProp.GetValue(config, null);
                if (name != null && !Equals(current, Enum.Parse(zipProp.PropertyType, name)))
                {
                    zipTarget = Enum.Parse(zipProp.PropertyType, name);
                    anyChange = true;
                    PropertyInfo zp = zipProp; object to = zipTarget;
                    ops.Add(new Op
                    {
                        What = "ZipStream",
                        From = current.ToString(),
                        To = to.ToString(),
                        Apply = delegate { },
                        Check = delegate { HardwareSpecificConfiguration a = camera.GetHardwareConfiguration(); return a != null && Equals(zp.GetValue(a, null), to); }
                    });
                }
            }
        }

        if (anyChange && ops.Count > 0)
        {
            // All hardware changes go through one SetHardwareConfiguration call, attached to the first op.
            object[] ct = codecTargets; object wt = wiseTarget; PropertyInfo zp = zipProp; object zt = zipTarget; bool w3 = enableWise3;
            ops[0].Apply = delegate
            {
                HardwareSpecificConfiguration cfg = camera.GetHardwareConfiguration();
                if (ct != null)
                    for (int i = 0; i < ct.Length && i < cfg.CodecConfig.Length; i++)
                        if (ct[i] != null) cfg.CodecConfig.SetValue(ct[i], i);
                if (wt != null && cfg is HanwhaCameraConfiguration)
                    FindProperty(cfg, "WiseStreamMode").SetValue(cfg, wt, null);
                if (w3 && cfg is HanwhaCameraConfiguration)
                    ((HanwhaCameraConfiguration)cfg).WiseStreamIIIEnabled = true;
                if (zp != null && zt != null) zp.SetValue(cfg, zt, null);
                camera.SetHardwareConfiguration(cfg);
            };
        }
        return ops;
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
        string a = codec.ToString().Replace(".", "").Replace(" ", "").Replace("-", "").ToUpperInvariant();
        string b = wanted.Replace(".", "").Replace(" ", "").Replace("-", "").ToUpperInvariant();
        return a == b || a.StartsWith(b);
    }

    // =========================================================================
    // Discover mode: shows what Security Center exposes for each camera.
    // =========================================================================

    private void Discover(Camera camera, VideoUnit unit)
    {
        WriteLog("   Stream usages: " + string.Join(", ", camera.StreamUsages.Select(u => u.Usage + " -> " + NameOf(u.Stream)).ToArray()));

        HardwareSpecificConfiguration hw = camera.GetHardwareConfiguration();
        WriteLog("   Hardware: " + DescribeHardware(camera));
        if (camera.HardwareCapabilities != null && camera.HardwareCapabilities.CodecChangeCapabilities != null)
            WriteLog("   Codec capabilities: " + camera.HardwareCapabilities.CodecChangeCapabilities.ToString().Replace("\r", "").Replace("\n", " | "));

        WriteLog("   Streams:");
        foreach (VideoStream s in GetAllStreams(camera))
        {
            VideoCompressionConfiguration c;
            try { c = s.VideoCompressions.FirstOrDefault(); }
            catch (Exception ex)
            {
                WriteLog("     " + s.Name + "  UNREADABLE video settings: " + (ex.InnerException ?? ex).Message);
                continue;
            }
            var res = GetSupportedResolutions(s);
            WriteLog("     " + s.Name + "  codec " + s.VideoCompressionAlgorithm
                + (c != null ? string.Format(CultureInfo.InvariantCulture, ", {0}x{1}, {2} fps, quality {3}, bit rate {4}, max {5}, key frame {6} {7}",
                    c.ResolutionX, c.ResolutionY, c.FrameRate, c.ImageQuality, c.BitRate, ReadInt(c, "MaximumAllowedBitRate"), c.KeyframeInterval, c.KeyframeIntervalMeasure) : "")
                + ", CBR " + s.ConstantBitRate
                + ", network " + ReadProperty(s, "PreferredConnectionType")
                + " (supports " + ReadProperty(s, "SupportedConnectionTypes") + ")");
            WriteLog("       supported resolutions: " + (res.Count > 0 ? string.Join(", ", res.Select(r => r.Width + "x" + r.Height).ToArray()) : "(none reported)"));
        }

        if (DiscoverFullDump)
        {
            DumpObject("Camera", camera);
            foreach (VideoStream s in GetAllStreams(camera))
            {
                DumpObject("VideoStream " + s.Name, s);
                if (s.VideoCompressionCapabilities != null) DumpObject("VideoStream " + s.Name + " .VideoCompressionCapabilities", s.VideoCompressionCapabilities);
            }
            if (unit != null) DumpObject("VideoUnit", unit);
        }
    }

    private string DescribeHardware(Camera camera)
    {
        Camera fresh = (Sdk.GetEntity(camera.Guid) as Camera) ?? camera;
        HardwareSpecificConfiguration hw = fresh.GetHardwareConfiguration();
        if (hw == null) return "(no hardware configuration)";
        string text = "codecs " + FormatValue(hw.CodecConfig);
        HanwhaCameraConfiguration h = hw as HanwhaCameraConfiguration;
        if (h != null)
        {
            text += ", WiseStream " + h.WiseStreamMode + " (options: " + string.Join(", ", Enum.GetNames(h.WiseStreamMode.GetType())) + ")"
                  + ", WiseStream III " + (h.WiseStreamIIIEnabled ? "On" : "Off");
        }
        text += ", usages: " + string.Join(", ", fresh.StreamUsages.Select(u => u.Usage + " -> " + NameOf(u.Stream)).ToArray());
        return text;
    }

    private string NameOf(Guid g)
    {
        Entity e = Sdk.GetEntity(g);
        return e != null ? e.Name : g.ToString();
    }

    private void DumpObject(string title, object obj)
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
                if (items.Count == 30) { items.Add("..."); break; }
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

    private static int? ReadInt(object obj, string name)
    {
        object v = ReadProperty(obj, name);
        if (v == null) return null;
        try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
        catch { return null; }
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
        public string Role, Codec, StreamName, NetworkSetting, KeyFrameUnit;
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
            st.StreamName = s.GetAttribute("streamName");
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
