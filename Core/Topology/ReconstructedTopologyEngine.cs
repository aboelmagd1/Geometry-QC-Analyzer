using System;
using System.Collections.Generic;
using System.Linq;
using ArcGIS.Core.Geometry;
using GeometryQCAddIn.Config;
using GeometryQCAddIn.Models;
using GeometryQCAddIn.Services;

namespace GeometryQCAddIn.Core.Topology
{
    /// <summary>
    /// Independent Reconstructed Topology engine:
    /// A. Reads original parcel polygons (read-only, multipart-safe, preserves SR).
    /// B. Extracts polygon boundaries to a line network.
    /// C. Nodes and planarizes the line network at XY tolerance/resolution.
    /// D. Reconstructs discrete polygon faces via GeometryEngine.ConstructPolygonsFromPolylines.
    /// E. Detects Duplicate Groups first, then classifies faces into Overlap (>=2 parcels), Valid (1 parcel), or Gap (0 parcels inside valid reference boundary).
    /// </summary>
    public static class ReconstructedTopologyEngine
    {
        public static List<IssueResult> Analyze(
            GeometryQCContext context,
            ReconstructedTopologySettings topoSettings)
        {
            var results = new List<IssueResult>();
            var features = context.Features;
            if (features == null || features.Count == 0) return results;

            var sr = context.SpatialReference;
            int areaDecimals = Math.Clamp(topoSettings.AreaDecimalPrecision, 0, 6);
            double minThickness = Math.Max(sr?.XYTolerance ?? 0.001, 0.0005);

            // Step 1: Dedicated Duplicate / Coincident Parcel Detection (runs before ordinary overlaps)
            DuplicateDetectionSummary dupSummary;
            if (topoSettings.EnableDuplicateDetection)
            {
                dupSummary = DuplicateParcelDetector.DetectDuplicates(context, topoSettings);
                results.AddRange(dupSummary.Issues);
            }
            else
            {
                dupSummary = new DuplicateDetectionSummary();
            }

            if (!topoSettings.EnableOverlapDetection && !topoSettings.EnableGapDetection)
            {
                return results;
            }

            // Step 2: Convert original parcel polygon boundaries to lines (without modifying source geometries)
            var boundaryPolylines = new List<Geometry>(features.Count);
            for (int i = 0; i < features.Count; i++)
            {
                context.ThrowIfCancellationRequested();
                var f = features[i];

                try
                {
                    var poly = f.Geometry;
                    if (poly == null || poly.IsEmpty) continue;

                    var boundary = GeometryEngine.Instance.Boundary(poly) as Polyline;
                    if ((boundary == null || boundary.IsEmpty) && !GeometryEngine.Instance.IsSimpleAsFeature(poly))
                    {
                        // Safely simplify a temporary clone only; never mutate source feature geometry
                        if (poly.Clone() is Polygon tempClone)
                        {
                            var simplified = GeometryEngine.Instance.SimplifyAsFeature(tempClone, true) as Polygon;
                            if (simplified != null && !simplified.IsEmpty)
                            {
                                boundary = GeometryEngine.Instance.Boundary(simplified) as Polyline;
                            }
                        }
                    }

                    if (boundary != null && !boundary.IsEmpty)
                    {
                        boundaryPolylines.Add(boundary);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LoggingService.Warning($"ReconstructedTopologyEngine skipped boundary extraction for OID {f.Oid}: {ex.Message}");
                }
            }

            if (boundaryPolylines.Count == 0) return results;

            // Step 3: Node and planarize the line network
            Polyline? nodedNetwork = null;
            try
            {
                var unionedLines = GeometryEngine.Instance.Union(boundaryPolylines) as Polyline;
                if (unionedLines != null && !unionedLines.IsEmpty)
                {
                    nodedNetwork = GeometryEngine.Instance.SimplifyPolyline(unionedLines, SimplifyType.Planar, true);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LoggingService.Warning($"ReconstructedTopologyEngine failed noding line network: {ex.Message}");
                return results;
            }

            if (nodedNetwork == null || nodedNetwork.IsEmpty) return results;

            // Step 5: Reconstruct polygon faces from the noded line network
            IReadOnlyList<Polygon> rawFaces;
            try
            {
                rawFaces = GeometryEngine.Instance.ConstructPolygonsFromPolylines(new[] { nodedNetwork });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LoggingService.Warning($"ReconstructedTopologyEngine failed reconstructing polygon faces: {ex.Message}");
                return results;
            }

            if (rawFaces == null || rawFaces.Count == 0) return results;

            // Decompose any multipart faces into discrete single-part faces
            var discreteFaces = new List<Polygon>(rawFaces.Count);
            foreach (var rf in rawFaces)
            {
                if (rf == null || rf.IsEmpty) continue;
                var parts = GeometryEngine.Instance.MultipartToSinglePart(rf);
                if (parts != null && parts.Count > 0)
                {
                    foreach (var part in parts)
                    {
                        if (part is Polygon sp && !sp.IsEmpty)
                        {
                            discreteFaces.Add(sp);
                        }
                    }
                }
                else
                {
                    discreteFaces.Add(rf);
                }
            }

            string defaultLayerName = features[0].LayerName;
            string defaultLayerUri = features[0].LayerUri;

            // Step 6: Compare each reconstructed face against original parcel polygons
            int faceId = 0;
            for (int i = 0; i < discreteFaces.Count; i++)
            {
                context.ThrowIfCancellationRequested();
                var facePoly = discreteFaces[i];
                faceId++;

                try
                {
                    if (facePoly.Extent.Width < minThickness && facePoly.Extent.Height < minThickness)
                    {
                        continue;
                    }

                    var repPoint = GeometryEngine.Instance.LabelPoint(facePoly) ?? facePoly.Extent.Center;
                    double faceAreaSqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(facePoly.Area), sr, repPoint);

                    double minOverlapSqM = Math.Max(topoSettings.MinOverlapAreaSqMeters, 1e-6);
                    double minGapSqM = Math.Max(topoSettings.MinGapAreaSqMeters, 1e-6);

                    if (faceAreaSqM < Math.Min(minOverlapSqM, minGapSqM))
                    {
                        continue;
                    }

                    // Find original parcels covering this face with positive intersection area
                    var candidates = context.SpatialIndex.QueryIntersects(facePoly.Extent);
                    var coveringParcels = new List<QCFeature>();
                    var seenKeys = new HashSet<string>();

                    foreach (var cand in candidates)
                    {
                        string fKey = DuplicateParcelDetector.GetFeatureKey(cand);
                        if (seenKeys.Contains(fKey)) continue;

                        try
                        {
                            var inter = GeometryEngine.Instance.Intersection(facePoly, cand.Geometry);
                            if (inter is Polygon interPoly && !interPoly.IsEmpty)
                            {
                                double interAreaSqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(interPoly.Area), sr, repPoint);
                                // Confirm genuine positive-area coverage (not a shared boundary touch)
                                if (interAreaSqM >= minOverlapSqM &&
                                    (interPoly.Extent.Width >= minThickness || interPoly.Extent.Height >= minThickness))
                                {
                                    seenKeys.Add(fKey);
                                    coveringParcels.Add(cand);
                                }
                            }
                        }
                        catch
                        {
                            // Isolate individual parcel intersection error
                        }
                    }

                    int coveringCount = coveringParcels.Count;

                    if (coveringCount == 1)
                    {
                        // Valid parcel face
                        continue;
                    }
                    else if (coveringCount >= 2)
                    {
                        if (!topoSettings.EnableOverlapDetection || faceAreaSqM < minOverlapSqM)
                        {
                            continue;
                        }

                        // Exclude faces where all covering parcels belong to the exact same Duplicate Group
                        if (AreAllParcelsInSameDuplicateGroup(coveringParcels, dupSummary.FeatureToDuplicateGroup))
                        {
                            continue;
                        }

                        // Refine face geometry directly from the covering original parcels so true curves (Arc/Bezier) and precision are preserved
                        var exactOverlapPoly = ExtractTrueCurveOverlapGeometry(facePoly, coveringParcels, sr, minOverlapSqM, minThickness);
                        if (exactOverlapPoly == null || exactOverlapPoly.IsEmpty)
                        {
                            // Face was a densification artifact along a curved shared boundary
                            continue;
                        }

                        var exactRepPoint = GeometryEngine.Instance.LabelPoint(exactOverlapPoly) ?? exactOverlapPoly.Extent.Center;
                        double exactAreaSqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(exactOverlapPoly.Area), sr, exactRepPoint);
                        if (exactAreaSqM < minOverlapSqM)
                        {
                            continue;
                        }

                        var orderedOids = coveringParcels.Select(p => p.Oid).Distinct().OrderBy(id => id).ToList();
                        var primary = coveringParcels.OrderBy(p => p.Oid).First();
                        double roundedArea = Math.Round(exactAreaSqM, areaDecimals, MidpointRounding.AwayFromZero);

                        results.Add(new ReconstructedTopologyIssueResult
                        {
                            CheckId = "CHK_RECONSTRUCTED_TOPOLOGY",
                            IssueType = "Overlap",
                            ReconstructedIssueType = "Overlap",
                            Oid = orderedOids[0],
                            RelatedOids = orderedOids.Skip(1).ToList(),
                            OriginalParcelIds = orderedOids,
                            CoveringParcelCount = coveringCount,
                            ReconstructedFaceId = faceId,
                            IssueAreaSqMeters = roundedArea,
                            DetectionMethod = "ReconstructedTopologyFace + ExactCurveIntersection",
                            LayerName = primary.LayerName,
                            LayerUri = primary.LayerUri,
                            Location = exactRepPoint,
                            IssueGeometry = exactOverlapPoly,
                            Value = Math.Round(exactAreaSqM, 4),
                            Unit = "m²",
                            Severity = nameof(IssueSeverity.Error),
                            Description = $"Reconstructed Face #{faceId} covered by {coveringCount} parcels (OIDs: {string.Join(", ", orderedOids)}). Overlap Area: {exactAreaSqM:F4} m²."
                        });
                    }
                    else // coveringCount == 0 -> Reconstructed Gap face (uncovered by any original parcel)
                    {
                        if (!topoSettings.EnableGapDetection || faceAreaSqM < minGapSqM)
                        {
                            continue;
                        }

                        // Refine gap geometry from surrounding original parcels so true curves (Arc/Bezier) and precision are preserved
                        var exactGapPoly = ExtractTrueCurveGapGeometry(facePoly, context, sr, minGapSqM, minThickness);
                        if (exactGapPoly == null || exactGapPoly.IsEmpty)
                        {
                            // Face was a densification artifact along a curved shared boundary
                            continue;
                        }

                        var exactRepPoint = GeometryEngine.Instance.LabelPoint(exactGapPoly) ?? exactGapPoly.Extent.Center;
                        double exactAreaSqM = UnitConverter.MapUnitsToSqMeters(Math.Abs(exactGapPoly.Area), sr, exactRepPoint);
                        if (exactAreaSqM < minGapSqM)
                        {
                            continue;
                        }

                        results.Add(new ReconstructedTopologyIssueResult
                        {
                            CheckId = "CHK_RECONSTRUCTED_TOPOLOGY",
                            IssueType = "Gap",
                            ReconstructedIssueType = "Gap",
                            Oid = null,
                            RelatedOids = new List<long>(),
                            OriginalParcelIds = new List<long>(),
                            CoveringParcelCount = 0,
                            ReconstructedFaceId = faceId,
                            IssueAreaSqMeters = Math.Round(exactAreaSqM, areaDecimals, MidpointRounding.AwayFromZero),
                            DetectionMethod = "ReconstructedTopologyFace + ExactCurveBoundary",
                            LayerName = defaultLayerName,
                            LayerUri = defaultLayerUri,
                            Location = exactRepPoint,
                            IssueGeometry = exactGapPoly,
                            Value = Math.Round(exactAreaSqM, 4),
                            Unit = "m²",
                            Severity = nameof(IssueSeverity.Warning),
                            Description = $"Reconstructed Face #{faceId}: Uncovered enclosed gap between parcels. Gap Area: {exactAreaSqM:F4} m²."
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LoggingService.Warning($"ReconstructedTopologyEngine error analyzing face #{faceId}: {ex.Message}");
                }
            }

            return results;
        }

        private static Polygon? ExtractTrueCurveOverlapGeometry(
            Polygon facePoly,
            List<QCFeature> coveringParcels,
            SpatialReference? sr,
            double minOverlapSqM,
            double minThickness)
        {
            try
            {
                Polygon? current = coveringParcels[0].Geometry;
                for (int i = 1; i < coveringParcels.Count; i++)
                {
                    if (current == null || current.IsEmpty) return null;
                    current = GeometryEngine.Instance.Intersection(current, coveringParcels[i].Geometry) as Polygon;
                }

                if (current == null || current.IsEmpty) return null;

                var parts = GeometryEngine.Instance.MultipartToSinglePart(current);
                var candidates = parts != null && parts.Count > 0
                    ? parts.OfType<Polygon>().Where(p => !p.IsEmpty).ToList()
                    : new List<Polygon> { current };

                Polygon? bestMatch = null;
                double bestInterArea = 0.0;

                foreach (var cand in candidates)
                {
                    if (cand.Extent.Width < minThickness && cand.Extent.Height < minThickness) continue;
                    var matchInter = GeometryEngine.Instance.Intersection(cand, facePoly) as Polygon;
                    if (matchInter != null && !matchInter.IsEmpty)
                    {
                        double area = Math.Abs(matchInter.Area);
                        if (area > bestInterArea)
                        {
                            bestInterArea = area;
                            bestMatch = cand;
                        }
                    }
                }

                return bestMatch;
            }
            catch
            {
                return null;
            }
        }

        private static Polygon? ExtractTrueCurveGapGeometry(
            Polygon facePoly,
            GeometryQCContext context,
            SpatialReference? sr,
            double minGapSqM,
            double minThickness)
        {
            try
            {
                double margin = Math.Max(minThickness * 20.0, UnitConverter.MetersToMapUnits(0.05, sr, facePoly.Extent.Center));
                var searchEnv = EnvelopeBuilderEx.CreateEnvelope(
                    facePoly.Extent.XMin - margin,
                    facePoly.Extent.YMin - margin,
                    facePoly.Extent.XMax + margin,
                    facePoly.Extent.YMax + margin,
                    sr);

                var neighbors = context.SpatialIndex.QueryIntersects(searchEnv);
                if (neighbors.Count == 0) return facePoly;

                var neighborGeoms = neighbors.Select(n => (Geometry)n.Geometry).ToList();
                var localUnion = neighborGeoms.Count == 1
                    ? neighborGeoms[0] as Polygon
                    : GeometryEngine.Instance.Union(neighborGeoms) as Polygon;
                if (localUnion == null || localUnion.IsEmpty) return facePoly;

                double pad = Math.Max(margin * 2.0, UnitConverter.MetersToMapUnits(1.0, sr, localUnion.Extent.Center));
                var outerEnv = EnvelopeBuilderEx.CreateEnvelope(
                    localUnion.Extent.XMin - pad,
                    localUnion.Extent.YMin - pad,
                    localUnion.Extent.XMax + pad,
                    localUnion.Extent.YMax + pad,
                    sr);
                var outerBox = PolygonBuilderEx.CreatePolygon(outerEnv, sr);
                var outerBoundary = GeometryEngine.Instance.Boundary(outerBox) as Polyline;

                var diff = GeometryEngine.Instance.Difference(outerBox, localUnion) as Polygon;
                if (diff != null && !diff.IsEmpty)
                {
                    var parts = GeometryEngine.Instance.MultipartToSinglePart(diff);
                    var holes = parts != null && parts.Count > 0
                        ? parts.OfType<Polygon>().Where(p => !p.IsEmpty).ToList()
                        : new List<Polygon> { diff };

                    Polygon? bestHole = null;
                    double bestOverlapArea = 0.0;

                    foreach (var hole in holes)
                    {
                        if (hole.Extent.Width < minThickness && hole.Extent.Height < minThickness) continue;

                        // Ignore exterior space that touches the outer bounding box
                        if (outerBoundary != null && !outerBoundary.IsEmpty &&
                            GeometryEngine.Instance.Intersects(hole, outerBoundary))
                        {
                            continue;
                        }

                        var matchInter = GeometryEngine.Instance.Intersection(hole, facePoly) as Polygon;
                        if (matchInter != null && !matchInter.IsEmpty)
                        {
                            double area = Math.Abs(matchInter.Area);
                            if (area > bestOverlapArea)
                            {
                                bestOverlapArea = area;
                                bestHole = hole;
                            }
                        }
                    }

                    if (bestHole != null)
                    {
                        return bestHole;
                    }
                }

                // Fallback: subtract true-curve neighbor union from facePoly directly.
                // If facePoly was only a curve-densification sliver inside localUnion, this returns empty (filtered out).
                // If facePoly is a genuine uncovered gap (even if unclosed on one side), this preserves true-curve edges and keeps the gap.
                var uncovered = GeometryEngine.Instance.Difference(facePoly, localUnion) as Polygon;
                if (uncovered == null || uncovered.IsEmpty) return null;
                if (uncovered.Extent.Width < minThickness && uncovered.Extent.Height < minThickness) return null;
                return uncovered;
            }
            catch
            {
                return facePoly;
            }
        }

        private static bool AreAllParcelsInSameDuplicateGroup(
            List<QCFeature> coveringParcels,
            Dictionary<string, string> featureToGroup)
        {
            if (coveringParcels.Count < 2 || featureToGroup.Count == 0) return false;

            string? commonGroup = null;
            for (int i = 0; i < coveringParcels.Count; i++)
            {
                string key = DuplicateParcelDetector.GetFeatureKey(coveringParcels[i]);
                if (!featureToGroup.TryGetValue(key, out string? groupId) || string.IsNullOrEmpty(groupId))
                {
                    return false;
                }

                if (commonGroup == null)
                {
                    commonGroup = groupId;
                }
                else if (commonGroup != groupId)
                {
                    return false;
                }
            }

            return commonGroup != null;
        }

        /// <summary>
        /// Removes CHK_RECONSTRUCTED_TOPOLOGY Overlap, Gap, and Duplicated issues that are already covered
        /// by existing CHK_OVERLAP, CHK_GAP, or CHK_DUPLICATE issues from the same QC run.
        /// Keeps any newly discovered Overlaps, Gaps, or near-Duplicates untouched.
        /// Must run on QueuedTask (MCT).
        /// </summary>
        public static void FilterAlreadyReportedIssues(List<IssueResult> rawIssues)
        {
            if (rawIssues == null || rawIssues.Count == 0) return;

            bool hasTopoIssues = rawIssues.Any(i => i.CheckId == "CHK_RECONSTRUCTED_TOPOLOGY");
            if (!hasTopoIssues) return;

            var existingOverlaps = rawIssues
                .Where(i => i.CheckId == "CHK_OVERLAP" && i.IssueGeometry is Polygon p && !p.IsEmpty)
                .Select(i => (Polygon)i.IssueGeometry!)
                .ToList();

            var existingGaps = rawIssues
                .Where(i => i.CheckId == "CHK_GAP" && i.IssueGeometry is Polygon p && !p.IsEmpty)
                .Select(i => (Polygon)i.IssueGeometry!)
                .ToList();

            // Collect all OIDs already reported by CHK_DUPLICATE
            var existingDuplicateOids = new HashSet<long>();
            foreach (var dup in rawIssues)
            {
                if (dup.CheckId != "CHK_DUPLICATE") continue;
                if (dup.Oid.HasValue) existingDuplicateOids.Add(dup.Oid.Value);
                if (dup.RelatedOids != null)
                {
                    for (int r = 0; r < dup.RelatedOids.Count; r++)
                    {
                        existingDuplicateOids.Add(dup.RelatedOids[r]);
                    }
                }
            }

            if (existingOverlaps.Count == 0 && existingGaps.Count == 0 && existingDuplicateOids.Count == 0) return;

            rawIssues.RemoveAll(issue =>
            {
                if (issue.CheckId != "CHK_RECONSTRUCTED_TOPOLOGY") return false;

                if (string.Equals(issue.IssueType, "Duplicated", StringComparison.OrdinalIgnoreCase) &&
                    existingDuplicateOids.Count > 0)
                {
                    if (issue is ReconstructedTopologyIssueResult topoDup && topoDup.OriginalParcelIds.Count > 0)
                    {
                        // Suppress only if all parcels in this duplicate group were already reported by CHK_DUPLICATE
                        return topoDup.OriginalParcelIds.All(oid => existingDuplicateOids.Contains(oid));
                    }
                    return false;
                }

                if (issue.IssueGeometry is not Polygon topoPoly || topoPoly.IsEmpty) return false;

                double topoArea = Math.Abs(topoPoly.Area);
                if (topoArea <= 0) return false;

                if (string.Equals(issue.IssueType, "Overlap", StringComparison.OrdinalIgnoreCase) && existingOverlaps.Count > 0)
                {
                    return IsAlreadyCoveredByExistingPolygons(topoPoly, topoArea, existingOverlaps);
                }

                if (string.Equals(issue.IssueType, "Gap", StringComparison.OrdinalIgnoreCase) && existingGaps.Count > 0)
                {
                    return IsAlreadyCoveredByExistingPolygons(topoPoly, topoArea, existingGaps);
                }

                return false;
            });
        }

        private static bool IsAlreadyCoveredByExistingPolygons(
            Polygon targetPoly,
            double targetArea,
            List<Polygon> existingPolygons)
        {
            var targetExtent = targetPoly.Extent;
            double maxSingleCoverage = 0.0;
            var intersectingParts = new List<Geometry>();

            for (int i = 0; i < existingPolygons.Count; i++)
            {
                var existing = existingPolygons[i];
                if (!targetExtent.Intersects(existing.Extent)) continue;

                try
                {
                    var inter = GeometryEngine.Instance.Intersection(targetPoly, existing);
                    if (inter is Polygon interPoly && !interPoly.IsEmpty)
                    {
                        double ratio = Math.Abs(interPoly.Area) / targetArea;
                        if (ratio >= 0.85) return true;
                        if (ratio > maxSingleCoverage) maxSingleCoverage = ratio;
                        intersectingParts.Add(interPoly);
                    }
                }
                catch
                {
                    // Ignore individual intersection errors
                }
            }

            if (intersectingParts.Count > 1)
            {
                try
                {
                    var unionCovered = GeometryEngine.Instance.Union(intersectingParts) as Polygon;
                    if (unionCovered != null && !unionCovered.IsEmpty)
                    {
                        return (Math.Abs(unionCovered.Area) / targetArea) >= 0.85;
                    }
                }
                catch
                {
                    // Ignore union fallback errors
                }
            }

            return false;
        }
    }
}
