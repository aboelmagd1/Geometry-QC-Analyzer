using System;
using System.IO;
using System.Text.Json;

namespace GeometryQCAddIn.Config
{
    /// <summary>
    /// Isolated configuration for the independent Reconstructed Topology &amp; Duplicate Parcels validation check.
    /// Persisted separately from GeometryQCSettings so existing settings, defaults, and schemas remain untouched.
    /// </summary>
    public class ReconstructedTopologySettings
    {
        public bool IsEnabled { get; set; } = true;
        public bool EnableOverlapDetection { get; set; } = true;
        public bool EnableGapDetection { get; set; } = true;
        public bool EnableDuplicateDetection { get; set; } = true;

        /// <summary>
        /// Number of decimal places used for rounded area comparison (Default: 2).
        /// </summary>
        public int AreaDecimalPrecision { get; set; } = 2;

        /// <summary>
        /// Number of decimal places used for boundary/vertex displacement comparison in meters (Default: 3).
        /// </summary>
        public int DisplacementDecimalPrecision { get; set; } = 3;

        /// <summary>
        /// Minimum positive overlap area in square meters to filter XY-tolerance micro-slivers.
        /// </summary>
        public double MinOverlapAreaSqMeters { get; set; } = 0.0001;

        /// <summary>
        /// Minimum positive gap area in square meters.
        /// </summary>
        public double MinGapAreaSqMeters { get; set; } = 0.0001;

        private static readonly string SettingsFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ArcGISPro_GeometryQC",
            "reconstructed_topology_settings.json");

        private static ReconstructedTopologySettings? _instance;
        public static ReconstructedTopologySettings Instance => _instance ??= Load();

        public static ReconstructedTopologySettings Load()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    var json = File.ReadAllText(SettingsFilePath);
                    var settings = JsonSerializer.Deserialize<ReconstructedTopologySettings>(json);
                    if (settings != null)
                    {
                        settings.ClampValues();
                        return settings;
                    }
                }
            }
            catch
            {
                // Fallback to defaults if file is unreadable
            }

            return new ReconstructedTopologySettings();
        }

        public void ClampValues()
        {
            AreaDecimalPrecision = Math.Clamp(AreaDecimalPrecision, 0, 6);
            DisplacementDecimalPrecision = Math.Clamp(DisplacementDecimalPrecision, 0, 6);
            if (MinOverlapAreaSqMeters < 0) MinOverlapAreaSqMeters = 0.0001;
            if (MinGapAreaSqMeters < 0) MinGapAreaSqMeters = 0.0001;
        }

        public void Save()
        {
            try
            {
                ClampValues();
                var dir = Path.GetDirectoryName(SettingsFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var options = new JsonSerializerOptions { WriteIndented = true };
                var json = JsonSerializer.Serialize(this, options);
                File.WriteAllText(SettingsFilePath, json);
            }
            catch
            {
                // Non-fatal if saving to disk fails
            }
        }

        public void ResetToDefaults()
        {
            IsEnabled = true;
            EnableOverlapDetection = true;
            EnableGapDetection = true;
            EnableDuplicateDetection = true;
            AreaDecimalPrecision = 2;
            DisplacementDecimalPrecision = 3;
            MinOverlapAreaSqMeters = 0.0001;
            MinGapAreaSqMeters = 0.0001;
            Save();
        }
    }
}
