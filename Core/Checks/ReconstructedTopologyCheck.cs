using System.Collections.Generic;
using System.Threading.Tasks;
using ArcGIS.Desktop.Framework.Threading.Tasks;
using GeometryQCAddIn.Config;
using GeometryQCAddIn.Core.Topology;
using GeometryQCAddIn.Models;

namespace GeometryQCAddIn.Core.Checks
{
    /// <summary>
    /// Independent Check 12: Reconstructed Topology &amp; Duplicate Parcels.
    /// Reconstructs polygon faces from parcel boundaries to independently classify
    /// Overlaps, Gaps (within an explicit reference boundary), and Duplicate/Coincident Parcels.
    /// Does not modify or interfere with existing CHK_OVERLAP, CHK_GAP, or CHK_DUPLICATE.
    /// </summary>
    public class ReconstructedTopologyCheck : IGeometryCheck
    {
        public string Id => "CHK_RECONSTRUCTED_TOPOLOGY";
        public string Name => "Reconstructed Topology & Duplicate Parcels";
        public string Description => "Detects parcel overlaps, gaps (within reference boundary), and duplicate/coincident parcels using reconstructed polygon topology.";

        public bool IsEnabled(GeometryQCSettings settings)
        {
            return ReconstructedTopologySettings.Instance.IsEnabled;
        }

        public Task<List<IssueResult>> RunAsync(GeometryQCContext context)
        {
            var topoSettings = ReconstructedTopologySettings.Instance;
            return QueuedTask.Run(() => ReconstructedTopologyEngine.Analyze(context, topoSettings));
        }
    }
}
