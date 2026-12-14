using System.Collections.Generic;

namespace GeometryQCAddIn.Models
{
    /// <summary>
    /// Extended result model for CHK_RECONSTRUCTED_TOPOLOGY.
    /// Inherits from IssueResult so existing UI, graphics, and export pipelines work seamlessly
    /// without altering the base IssueResult schema.
    /// </summary>
    public class ReconstructedTopologyIssueResult : IssueResult
    {
        public string ValidationId => "CHK_RECONSTRUCTED_TOPOLOGY";

        /// <summary>
        /// Independent classification: "Overlap", "Gap", or "Duplicated".
        /// </summary>
        public string ReconstructedIssueType { get; set; } = string.Empty;

        public double IssueAreaSqMeters { get; set; }

        public List<long> OriginalParcelIds { get; set; } = new List<long>();

        public int CoveringParcelCount { get; set; }

        public string? DuplicateGroupId { get; set; }

        public int? DuplicateFeatureCount { get; set; }

        public double? AreaDifferenceSqMeters { get; set; }

        public double? DisplacementMeters { get; set; }

        public int? ReconstructedFaceId { get; set; }

        public string DetectionMethod { get; set; } = string.Empty;
    }
}
