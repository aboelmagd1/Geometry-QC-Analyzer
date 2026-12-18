using System;
using System.Collections.Generic;
using System.Linq;
using ArcGIS.Core.Geometry;
using GeometryQCAddIn.Config;
using GeometryQCAddIn.Models;
using GeometryQCAddIn.Services;

namespace GeometryQCAddIn.Core.Topology
{
    public class DuplicateDetectionSummary
    {
        public List<ReconstructedTopologyIssueResult> Issues { get; } = new List<ReconstructedTopologyIssueResult>();

        /// <summary>
        /// Maps each feature key ("LayerUri##Oid") to its DuplicateGroupId if it belongs to a duplicate group.
        /// Used by overlap classification to avoid double-reporting identical coincident parcels as ordinary overlaps.
        /// </summary>
        public Dictionary<string, string> FeatureToDuplicateGroup { get; } = new Dictionary<string, string>();
    }

    /// <summary>
    /// Dedicated, independent duplicate / coincident parcel detector.
    /// Uses spatial indexing, rounded area comparison (default 2 decimals), geometric intersection,
    /// symmetric difference, and bidirectional boundary vertex displacement (default 3 decimals).
    /// Groups 2+ coincident parcels into a single duplicate group.
    /// </summary>
    public static class DuplicateParcelDetector
    {
        public static DuplicateDetectionSummary DetectDuplicates(
            GeometryQCContext context,
            ReconstructedTopologySettings topoSettings)
        {
            var summary = new DuplicateDetectionSummary();
            var features = context.Features;
            if (features.Count < 2) return summary;

            var sr = context.SpatialReference;
            int areaDecimals = Math.Clamp(topoSettings.AreaDecimalPrecision, 0, 6);
            int dispDecimals = Math.Clamp(topoSettings.DisplacementDecimalPrecision, 0, 6);

            // Use spatial index to generate candidate overlapping pairs without O(n^2) brute force
            var candidatePairs = context.SpatialIndex.FindCandidateOverlappingPairs();
            if (candidatePairs.Count == 0) return summary;

            // Union-Find over feature indices to group 3+ coincident parcels into one duplicate group
            var featureIndexByKey = new Dictionary<string, int>(features.Count);
            for (int i = 0; i < features.Count; i++)
            {
                string key = GetFeatureKey(features[i]);
                if (!featureIndexByKey.ContainsKey(key))
                {
                    featureIndexByKey[key] = i;
                }
            }

            int[] parent = Enumerable.Range(0, features.Count).ToArray();
            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }
            void Union(int a, int b)
            {
                int ra = Find(a);
                int rb = Find(b);
                if (ra != rb) parent[rb] = ra;
            }

            // Track pair metrics for reporting representative group diagnostics
            var pairMetrics = new Dictionary<(int, int), (double AreaDiffSqM, double DispMeters)>();

            for (int i = 0; i < candidatePairs.Count; i++)
            {
                context.ThrowIfCancellationRequested();
                var (fA, fB) = candidatePairs[i];

                string keyA = GetFeatureKey(fA);
                string keyB = GetFeatureKey(fB);
                if (keyA == keyB) continue;

                try
                {
                    if (!IsValidPolygon(fA.Geometry) || !IsValidPolygon(fB.Geometry))
                    {
                        continue;
                    }

                    // Ensure matching spatial reference before area & distance comparison
                    if (fA.Geometry.SpatialReference != null && fB.Geometry.SpatialReference != null &&
                        !fA.Geometry.SpatialReference.IsEqual(fB.Geometry.SpatialReference))
                    {
                        continue;
                    }

                    // Preserve segment/line type fidelity: a true-curve parcel (Arc/Bezier) and a straight-line parcel are not identical
                    if (fA.Geometry.HasCurves != fB.Geometry.HasCurves)
                    {
                        continue;
                    }

                    var repPoint = fA.Extent.Center;
                    double areaASqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(fA.Area), sr, repPoint);
                    double areaBSqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(fB.Area), sr, repPoint);

                    if (areaASqM <= 0 || areaBSqM <= 0) continue;

                    double roundedAreaA = Math.Round(areaASqM, areaDecimals, MidpointRounding.AwayFromZero);
                    double roundedAreaB = Math.Round(areaBSqM, areaDecimals, MidpointRounding.AwayFromZero);

                    // 1. Area similarity filter (never sufficient alone)
                    if (roundedAreaA != roundedAreaB) continue;

                    // 2. Geometric intersection check (rejects equal-area parcels in different locations or touching-only)
                    var interGeom = GeometryEngine.Instance.Intersection(fA.Geometry, fB.Geometry);
                    if (interGeom is not Polygon interPoly || interPoly.IsEmpty) continue;

                    double interAreaSqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(interPoly.Area), sr, repPoint);
                    double maxAreaSqM = Math.Max(areaASqM, areaBSqM);
                    if (interAreaSqM / maxAreaSqM < 0.90) continue;

                    // 3. Bidirectional boundary displacement check (Hausdorff-style vertex-to-boundary distance)
                    double dispMeters = ComputeMaxBoundaryDisplacementMeters(fA.Geometry, fB.Geometry, sr, repPoint);
                    double roundedDisp = Math.Round(dispMeters, dispDecimals, MidpointRounding.AwayFromZero);
                    if (roundedDisp > 0.0) continue;

                    // 4. Symmetric difference verification: ensure no unaccounted non-coincident region
                    var symDiff = GeometryEngine.Instance.SymmetricDifference(fA.Geometry, fB.Geometry);
                    if (symDiff is Polygon symPoly && !symPoly.IsEmpty)
                    {
                        double symAreaSqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(symPoly.Area), sr, repPoint);
                        double areaTolSqM = Math.Pow(10.0, -areaDecimals);
                        // Allow small boundary sliver proportional to perimeter * displacement tolerance
                        double dispTolM = 0.5 * Math.Pow(10.0, -dispDecimals);
                        double perimM = UnitConverter.MapUnitsToCentimeters(fA.Length, sr, repPoint) / 100.0;
                        double maxAllowedSymArea = Math.Max(areaTolSqM, perimM * dispTolM);
                        if (symAreaSqM > maxAllowedSymArea) continue;
                    }

                    if (featureIndexByKey.TryGetValue(keyA, out int idxA) &&
                        featureIndexByKey.TryGetValue(keyB, out int idxB))
                    {
                        Union(idxA, idxB);
                        var orderedPair = idxA < idxB ? (idxA, idxB) : (idxB, idxA);
                        pairMetrics[orderedPair] = (Math.Abs(areaASqM - areaBSqM), dispMeters);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LoggingService.Warning($"DuplicateParcelDetector skipped pair ({fA.Oid}, {fB.Oid}): {ex.Message}");
                }
            }

            // Build connected duplicate groups
            var groupsByRoot = new Dictionary<int, List<int>>();
            for (int i = 0; i < features.Count; i++)
            {
                int root = Find(i);
                if (!groupsByRoot.TryGetValue(root, out var members))
                {
                    members = new List<int>();
                    groupsByRoot[root] = members;
                }
                members.Add(i);
            }

            int groupNumber = 0;
            foreach (var kvp in groupsByRoot)
            {
                var memberIndices = kvp.Value;
                if (memberIndices.Count < 2) continue;

                groupNumber++;
                string groupId = $"DUP_GRP_{groupNumber:D3}";

                var memberFeatures = memberIndices.Select(idx => features[idx]).OrderBy(f => f.Oid).ToList();
                var primary = memberFeatures[0];
                var allOids = memberFeatures.Select(f => f.Oid).Distinct().ToList();
                var relatedOids = allOids.Skip(1).ToList();

                foreach (var mf in memberFeatures)
                {
                    summary.FeatureToDuplicateGroup[GetFeatureKey(mf)] = groupId;
                }

                // Compute max area difference & max displacement observed within the group
                double maxAreaDiff = 0.0;
                double maxDisp = 0.0;
                for (int a = 0; a < memberIndices.Count; a++)
                {
                    for (int b = a + 1; b < memberIndices.Count; b++)
                    {
                        var pair = memberIndices[a] < memberIndices[b]
                            ? (memberIndices[a], memberIndices[b])
                            : (memberIndices[b], memberIndices[a]);
                        if (pairMetrics.TryGetValue(pair, out var m))
                        {
                            if (m.AreaDiffSqM > maxAreaDiff) maxAreaDiff = m.AreaDiffSqM;
                            if (m.DispMeters > maxDisp) maxDisp = m.DispMeters;
                        }
                    }
                }

                var repPoint = GeometryEngine.Instance.LabelPoint(primary.Geometry) ?? primary.Extent.Center;
                double areaSqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(primary.Area), sr, repPoint);

                summary.Issues.Add(new ReconstructedTopologyIssueResult
                {
                    CheckId = "CHK_RECONSTRUCTED_TOPOLOGY",
                    IssueType = "Duplicated",
                    ReconstructedIssueType = "Duplicated",
                    Oid = primary.Oid,
                    RelatedOids = relatedOids,
                    OriginalParcelIds = allOids,
                    CoveringParcelCount = memberFeatures.Count,
                    DuplicateGroupId = groupId,
                    DuplicateFeatureCount = memberFeatures.Count,
                    IssueAreaSqMeters = Math.Round(areaSqM, areaDecimals, MidpointRounding.AwayFromZero),
                    AreaDifferenceSqMeters = Math.Round(maxAreaDiff, areaDecimals + 2, MidpointRounding.AwayFromZero),
                    DisplacementMeters = Math.Round(maxDisp, dispDecimals + 1, MidpointRounding.AwayFromZero),
                    DetectionMethod = "SpatialIndex + RoundedArea + Intersection + SymmetricDifference + BoundaryDisplacement",
                    LayerName = primary.LayerName,
                    LayerUri = primary.LayerUri,
                    Location = repPoint,
                    IssueGeometry = primary.Geometry,
                    Value = Math.Round(areaSqM, areaDecimals, MidpointRounding.AwayFromZero),
                    Unit = "m²",
                    Severity = nameof(IssueSeverity.Error),
                    Description = $"Duplicate Group {groupId} ({memberFeatures.Count} coincident parcels): OIDs [{string.Join(", ", allOids)}]. " +
                                  $"Area: {Math.Round(areaSqM, areaDecimals):F2} m², AreaDiff: {maxAreaDiff:F4} m², MaxDisp: {maxDisp:F4} m."
                });
            }

            return summary;
        }

        private static double ComputeMaxBoundaryDisplacementMeters(
            Polygon polyA,
            Polygon polyB,
            SpatialReference? sr,
            MapPoint samplePoint)
        {
            var boundaryA = GeometryEngine.Instance.Boundary(polyA) as Polyline;
            var boundaryB = GeometryEngine.Instance.Boundary(polyB) as Polyline;
            if (boundaryA == null || boundaryB == null || boundaryA.IsEmpty || boundaryB.IsEmpty)
            {
                return double.MaxValue;
            }

            double maxDistMapUnits = 0.0;

            foreach (var pt in polyA.Points)
            {
                double d = GeometryEngine.Instance.Distance(pt, boundaryB);
                if (d > maxDistMapUnits) maxDistMapUnits = d;
            }

            foreach (var pt in polyB.Points)
            {
                double d = GeometryEngine.Instance.Distance(pt, boundaryA);
                if (d > maxDistMapUnits) maxDistMapUnits = d;
            }

            // Sample interior points on curved segments (Arc / Bezier) so curve bulge differences are measured accurately
            maxDistMapUnits = Math.Max(maxDistMapUnits, ComputeMaxCurveSegmentSampleDistance(polyA, boundaryB));
            maxDistMapUnits = Math.Max(maxDistMapUnits, ComputeMaxCurveSegmentSampleDistance(polyB, boundaryA));

            return UnitConverter.MapUnitsToCentimeters(maxDistMapUnits, sr, samplePoint) / 100.0;
        }

        private static double ComputeMaxCurveSegmentSampleDistance(Polygon poly, Polyline oppositeBoundary)
        {
            if (!poly.HasCurves) return 0.0;

            double maxDist = 0.0;
            foreach (var part in poly.Parts)
            {
                foreach (var seg in part)
                {
                    if (!seg.IsCurve) continue;

                    for (int s = 1; s <= 3; s++)
                    {
                        double ratio = s * 0.25;
                        var curvePt = GeometryEngine.Instance.QueryPoint(
                            seg,
                            SegmentExtensionType.NoExtension,
                            ratio,
                            AsRatioOrLength.AsRatio);

                        if (curvePt != null && !curvePt.IsEmpty)
                        {
                            double d = GeometryEngine.Instance.Distance(curvePt, oppositeBoundary);
                            if (d > maxDist) maxDist = d;
                        }
                    }
                }
            }

            return maxDist;
        }

        private static bool IsValidPolygon(Polygon? poly)
        {
            return poly != null && !poly.IsEmpty && poly.PointCount >= 3;
        }

        public static string GetFeatureKey(QCFeature f) => $"{f.LayerUri}##{f.Oid}";
    }
}
