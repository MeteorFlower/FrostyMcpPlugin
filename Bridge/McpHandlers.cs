using Frosty.Core;
using FrostySdk;
using FrostySdk.IO;
using FrostySdk.Managers;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;

namespace FrostyMcpPlugin.Bridge
{
    internal static class McpHandlers
    {
        private const int DefaultLimit = 100;
        private const int MaxLimit = 10000;
        private const int DefaultXmlMaxChars = 60000;

        public static object Ping(JObject _)
        {
            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["pong"] = true,
                ["version"] = McpBridgeServer.Version,
                ["pipe"] = McpBridgeServer.PipeName,
                ["profile_loaded"] = App.AssetManager != null,
                ["profile"] = ProfilesLibrary.ProfileName ?? "",
                ["selected_asset"] = App.SelectedAsset?.Name
            };
        }

        public static object GetEditorInfo(JObject _)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            var ebxCount = App.AssetManager.GetEbxCount();
            var dirtyCount = App.AssetManager.GetDirtyCount();

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["version"] = McpBridgeServer.Version,
                ["profile"] = ProfilesLibrary.ProfileName ?? "",
                ["display_name"] = ProfilesLibrary.DisplayName ?? "",
                ["data_version"] = ProfilesLibrary.DataVersion,
                ["selected_pack"] = App.SelectedPack ?? "",
                ["selected_asset"] = SerializeEbxEntry(App.SelectedAsset),
                ["ebx_count"] = ebxCount,
                ["dirty_count"] = dirtyCount,
                ["sdk_version"] = TypeLibrary.GetSdkVersion().ToString()
            };
        }

        public static object GetSelectedAsset(JObject _)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            AssetEntry opened = null;
            try
            {
                opened = InvokeOnUi(() => App.EditorWindow?.GetOpenedAssetEntry());
            }
            catch
            {
                // Editor window may not exist yet
            }

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["selected"] = SerializeAssetEntry(App.SelectedAsset),
                ["opened"] = SerializeAssetEntry(opened)
            };
        }

        public static object OpenAsset(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string name = p.Value<string>("name");
            string guidStr = p.Value<string>("guid");
            bool createDefault = p.Value<bool?>("create_default_editor") ?? true;
            string kind = (p.Value<string>("kind") ?? "ebx").Trim().ToLowerInvariant();

            AssetEntry assetEntry;
            if (kind == "ebx")
            {
                assetEntry = ResolveEbxEntry(name, guidStr);
                if (assetEntry == null)
                    return Error("EBX asset not found", "NOT_FOUND");
            }
            else if (kind == "res")
            {
                assetEntry = string.IsNullOrEmpty(guidStr) || !ulong.TryParse(guidStr, out ulong rid)
                    ? (string.IsNullOrEmpty(name) ? null : App.AssetManager.GetResEntry(name))
                    : App.AssetManager.GetResEntry(rid);
                if (assetEntry == null)
                    return Error("RES asset not found", "NOT_FOUND");
            }
            else if (kind == "chunk")
            {
                string idText = string.IsNullOrEmpty(guidStr) ? name : guidStr;
                assetEntry = Guid.TryParse(idText, out Guid chunkId) ? App.AssetManager.GetChunkEntry(chunkId) : null;
                if (assetEntry == null)
                    return Error("Chunk not found", "NOT_FOUND");
            }
            else
            {
                return Error("kind must be ebx, res or chunk", "INVALID_PARAMS");
            }

            try
            {
                InvokeOnUi(() =>
                {
                    if (App.EditorWindow == null)
                        throw new InvalidOperationException("Editor window is not available");
                    App.EditorWindow.OpenAsset(assetEntry, createDefault);
                });
            }
            catch (Exception ex)
            {
                return Error(ex.Message, "OPEN_FAILED");
            }

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["kind"] = kind,
                ["asset"] = SerializeAssetEntry(assetEntry)
            };
        }

        public static object SearchEbx(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string query = (p.Value<string>("query") ?? p.Value<string>("name") ?? "").Trim().ToLowerInvariant();
            string typeFilter = (p.Value<string>("type") ?? "").Trim();
            bool modifiedOnly = p.Value<bool?>("modified_only") ?? false;
            int offset = Math.Max(0, p.Value<int?>("offset") ?? 0);
            int limit = ClampLimit(p.Value<int?>("limit") ?? DefaultLimit);

            IEnumerable<EbxAssetEntry> source = App.AssetManager.EnumerateEbx(
                type: typeFilter,
                modifiedOnly: modifiedOnly);

            if (!string.IsNullOrEmpty(query))
            {
                source = source.Where(e =>
                    (e.Name != null && e.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (e.Type != null && e.Type.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
            }

            List<EbxAssetEntry> all = source.ToList();
            List<object> page = all.Skip(offset).Take(limit).Select(SerializeEbxEntry).Cast<object>().ToList();

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["total"] = all.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["returned"] = page.Count,
                ["assets"] = page
            };
        }

        public static object GetEbxEntry(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            EbxAssetEntry entry = ResolveEbxEntry(p.Value<string>("name"), p.Value<string>("guid"));
            if (entry == null)
                return Error("EBX asset not found", "NOT_FOUND");

            Dictionary<string, object> result = SerializeEbxEntry(entry);
            result["success"] = true;
            result["is_modified"] = entry.IsModified;
            AttachBundleInfo(result, entry);

            int linkedLimit = ClampLimit(p.Value<int?>("linked_limit") ?? 200);
            List<AssetEntry> linked = entry.LinkedAssets.ToList();
            result["linked_count"] = linked.Count;
            result["linked_assets"] = linked.Take(linkedLimit).Select(SerializeAssetEntry).ToList();
            if (linked.Count > linkedLimit)
                result["linked_truncated"] = true;
            return result;
        }

        public static object GetEbxXml(JObject p)
        {
            return ExportEbxText(p, xml: true);
        }

        public static object GetEbxYaml(JObject p)
        {
            return ExportEbxText(p, xml: false);
        }

        private static object ExportEbxText(JObject p, bool xml)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            EbxAssetEntry entry = ResolveEbxEntry(p.Value<string>("name"), p.Value<string>("guid"));
            if (entry == null)
                return Error("EBX asset not found", "NOT_FOUND");

            int maxChars = p.Value<int?>("max_chars") ?? DefaultXmlMaxChars;
            if (maxChars <= 0)
                maxChars = DefaultXmlMaxChars;
            int charOffset = Math.Max(0, p.Value<int?>("char_offset") ?? 0);
            bool summary = p.Value<bool?>("summary") ?? false;
            string filter = (p.Value<string>("filter") ?? "").Trim();

            try
            {
                EbxAsset asset = App.AssetManager.GetEbx(entry);
                if (asset == null)
                    return Error("Failed to load EBX data", "LOAD_FAILED");

                int expectedObjects = asset.Objects.Count();
                string text;
                using (MemoryStream ms = new MemoryStream())
                {
                    if (xml)
                    {
                        // This fork's writer takes (EbxAsset, Stream, AssetManager,
                        // tabSize, writeOffsets) and WriteObjects() has no arguments,
                        // reading asset.Objects instead.
                        // Official 1.0.6.3 uses (Stream, AssetManager) plus
                        // WriteObjects(IEnumerable<object>), so its examples do not port.
                        // Frosty 1.0.6.3: EbxXmlWriter is (Stream, AssetManager) and
                        // WriteObjects takes the object list. asset.Objects (not
                        // RootObjects) so PointerRef-referenced components appear too.
                        Config.Get<int>("ExportTabSize", 2);
                        using (EbxXmlWriter writer = new EbxXmlWriter(ms, App.AssetManager))
                            writer.WriteObjects(asset.Objects);
                    }
                    else
                    {
                        using (EbxYamlWriter writer = new EbxYamlWriter(ms, App.AssetManager))
                            writer.WriteObjects(asset.Objects);
                    }
                    text = Encoding.UTF8.GetString(ms.ToArray());
                }

                // Root-level YAML entries are written as "  Type <guid> :". If the
                // lazy object table was not fully populated on the first pass, the
                // old code silently returned a short document. Warm the graph with
                // an XML pass and retry once; if it still disagrees, say so.
                int yamlObjects = -1;
                bool yamlMismatch = false;
                if (!xml)
                {
                    Func<string, int> countYamlObjects = s =>
                        Regex.Matches(s, @"(?m)^  [A-Za-z_][A-Za-z0-9_]* <[0-9a-fA-F-]+> :").Count;
                    yamlObjects = countYamlObjects(text);
                    yamlMismatch = yamlObjects < expectedObjects;
                    if (yamlMismatch)
                    {
                        WarmXmlObjectGraph(asset);
                        using (MemoryStream retry = new MemoryStream())
                        {
                            using (EbxYamlWriter writer = new EbxYamlWriter(retry, App.AssetManager))
                                writer.WriteObjects(asset.Objects);
                            text = Encoding.UTF8.GetString(retry.ToArray());
                        }
                        yamlObjects = countYamlObjects(text);
                        yamlMismatch = yamlObjects < expectedObjects;
                    }
                }

                if (summary)
                {
                    // Count objects by type. Scanning the serialized text only worked
                    // for XML; YAML has no tags, so the summary was always empty.
                    var counts = new Dictionary<string, int>();
                    foreach (object obj in asset.Objects)
                    {
                        string tag = obj.GetType().Name;
                        counts[tag] = counts.TryGetValue(tag, out int n) ? n + 1 : 1;
                    }
                    var top = counts
                        .OrderByDescending(kv => kv.Value)
                        .Take(40)
                        .ToDictionary(kv => kv.Key, kv => kv.Value);
                    return new Dictionary<string, object>
                    {
                        ["success"] = true,
                        ["name"] = entry.Name,
                        ["type"] = entry.Type,
                        ["guid"] = entry.Guid.ToString(),
                        ["format"] = xml ? "xml" : "yaml",
                        ["summary"] = true,
                        ["object_count"] = asset.Objects.Count(),
                        ["length"] = text.Length,
                        ["elements"] = top
                    };
                }

                if (!string.IsNullOrEmpty(filter))
                {
                    int filterContext = p.Value<int?>("filter_context") ?? 1;
                    if (filterContext < 0)
                        filterContext = 0;
                    if (filterContext > 500)
                        filterContext = 500;

                    string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

                    // YAML puts a key and its value on separate lines, so returning only
                    // the matching line drops the value the caller is looking for.
                    // Keep the hit plus filterContext following lines, in order and
                    // without duplicates when hits are adjacent.
                    var keep = new SortedSet<int>();
                    int matchLines = 0;
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (lines[i].IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        matchLines++;
                        int last = Math.Min(lines.Length - 1, i + filterContext);
                        for (int k = i; k <= last; k++)
                            keep.Add(k);
                    }
                    string filtered = string.Join("\n", keep.Select(i => lines[i]));
                    bool offsetClamped = charOffset > filtered.Length;
                    if (offsetClamped)
                        charOffset = filtered.Length;
                    string slice = filtered.Substring(charOffset);
                    bool cut = slice.Length > maxChars;
                    if (cut)
                        slice = slice.Substring(0, maxChars);
                    return new Dictionary<string, object>
                    {
                        ["success"] = true,
                        ["name"] = entry.Name,
                        ["type"] = entry.Type,
                        ["guid"] = entry.Guid.ToString(),
                        ["format"] = xml ? "xml" : "yaml",
                        ["object_count_expected"] = expectedObjects,
                        ["yaml_object_count"] = yamlObjects,
                        ["warning"] = yamlMismatch
                            ? "YAML_OBJECT_COUNT_MISMATCH: wrote " + yamlObjects + " root objects, asset table has " + expectedObjects + "; some objects may still be missing."
                            : null,
                        ["filter"] = filter,
                        ["filter_context"] = filterContext,
                        // Matching lines only. Counting the context lines as matches
                        // made the number disagree with the hits a reader could see
                        // and with a plain grep of the same filter.
                        ["match_count"] = matchLines,
                        ["line_count"] = keep.Count,
                        ["truncated"] = cut,
                        ["offset_clamped"] = offsetClamped,
                        ["char_offset"] = charOffset,
                        ["next_offset"] = cut ? charOffset + maxChars : -1,
                        ["total_length"] = filtered.Length,
                        ["length"] = slice.Length,
                        ["content"] = slice
                    };
                }

                if (charOffset > text.Length)
                    charOffset = text.Length;
                string body = text.Substring(charOffset);
                bool truncated = body.Length > maxChars;
                if (truncated)
                    body = body.Substring(0, maxChars);

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["name"] = entry.Name,
                    ["type"] = entry.Type,
                    ["guid"] = entry.Guid.ToString(),
                    ["format"] = xml ? "xml" : "yaml",
                    ["object_count_expected"] = expectedObjects,
                    ["yaml_object_count"] = yamlObjects,
                    ["warning"] = yamlMismatch
                        ? "YAML_OBJECT_COUNT_MISMATCH: wrote " + yamlObjects + " root objects, asset table has " + expectedObjects + "; some objects may still be missing."
                        : null,
                    ["truncated"] = truncated,
                    ["char_offset"] = charOffset,
                    ["next_offset"] = truncated ? charOffset + maxChars : -1,
                    ["total_length"] = text.Length,
                    ["length"] = body.Length,
                    ["content"] = body
                };
            }
            catch (Exception ex)
            {
                return Error(ex.Message, "EXPORT_FAILED");
            }
        }

        // 1.0.7.0's EbxXmlWriter takes (asset, stream, am, tab, offsets) and
        // WriteObjects() has no arguments; stock 1.0.6.3 takes (stream, am) and
        // WriteObjects(IEnumerable<object>). Invoke whichever exists so the same
        // source builds against both trees.
        private static void WarmXmlObjectGraph(EbxAsset asset)
        {
            using (MemoryStream warm = new MemoryStream())
            {
                object writer = null;
                try
                {
                    Type writerType = typeof(EbxXmlWriter);
                    var five = writerType.GetConstructor(new[]
                    {
                        typeof(EbxAsset), typeof(Stream), typeof(AssetManager), typeof(int), typeof(bool)
                    });
                    if (five != null)
                    {
                        writer = five.Invoke(new object[] { asset, warm, App.AssetManager, 2, false });
                        writerType.GetMethod("WriteObjects", Type.EmptyTypes)?.Invoke(writer, null);
                    }
                    else
                    {
                        var two = writerType.GetConstructor(new[] { typeof(Stream), typeof(AssetManager) });
                        if (two == null)
                            return;
                        writer = two.Invoke(new object[] { warm, App.AssetManager });
                        writerType.GetMethod("WriteObjects", new[] { typeof(IEnumerable<object>) })
                            ?.Invoke(writer, new object[] { asset.Objects });
                    }
                }
                finally
                {
                    (writer as IDisposable)?.Dispose();
                }
            }
        }

        public static object ListModifiedAssets(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string kind = (p.Value<string>("kind") ?? "all").Trim().ToLowerInvariant();
            int offset = Math.Max(0, p.Value<int?>("offset") ?? 0);
            int limit = ClampLimit(p.Value<int?>("limit") ?? DefaultLimit);

            // The page window is decided first; entries outside it are counted but
            // never serialized.
            int total = 0;
            List<object> page = new List<object>(limit);
            Action<Func<object>> take = serialize =>
            {
                int index = total++;
                if (index < offset || page.Count >= limit)
                    return;
                page.Add(serialize());
            };

            if (kind == "all" || kind == "ebx")
            {
                // Only directly modified assets are written to a .fbmod; a linked-only
                // change exports through the RES instead. Pass include_linked=true to
                // see the indirect ones anyway.
                bool includeLinked = p.Value<bool?>("include_linked") ?? false;
                foreach (EbxAssetEntry e in App.AssetManager.EnumerateEbx(modifiedOnly: true, includeLinked: includeLinked))
                {
                    EbxAssetEntry captured = e;
                    take(() => SerializeEbxEntry(captured));
                }
            }
            if (kind == "all" || kind == "res")
            {
                foreach (ResAssetEntry e in App.AssetManager.EnumerateRes(modifiedOnly: true))
                {
                    ResAssetEntry captured = e;
                    take(() => SerializeResEntry(captured));
                }
            }
            if (kind == "all" || kind == "chunk")
            {
                foreach (ChunkAssetEntry e in App.AssetManager.EnumerateChunks(modifiedOnly: true))
                {
                    ChunkAssetEntry captured = e;
                    take(() => SerializeChunkEntry(captured));
                }
            }
            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["total"] = total,
                ["offset"] = offset,
                ["limit"] = limit,
                ["returned"] = page.Count,
                ["assets"] = page
            };
        }

        public static object SearchRes(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string query = (p.Value<string>("query") ?? "").Trim();
            bool modifiedOnly = p.Value<bool?>("modified_only") ?? false;
            int offset = Math.Max(0, p.Value<int?>("offset") ?? 0);
            int limit = ClampLimit(p.Value<int?>("limit") ?? DefaultLimit);

            IEnumerable<ResAssetEntry> source = App.AssetManager.EnumerateRes(modifiedOnly: modifiedOnly);
            if (!string.IsNullOrEmpty(query))
            {
                source = source.Where(e =>
                    e.Name != null && e.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            List<ResAssetEntry> all = source.ToList();
            List<object> page = all.Skip(offset).Take(limit).Select(SerializeResEntry).Cast<object>().ToList();

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["total"] = all.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["returned"] = page.Count,
                ["assets"] = page
            };
        }

        public static object GetResEntry(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string name = p.Value<string>("name");
            ResAssetEntry entry = null;

            if (!string.IsNullOrEmpty(name))
                entry = App.AssetManager.GetResEntry(name);

            if (entry == null && p["res_rid"] != null)
            {
                try
                {
                    ulong rid = Convert.ToUInt64(p["res_rid"].ToString());
                    entry = App.AssetManager.GetResEntry(rid);
                }
                catch
                {
                    return Error("Invalid res_rid", "INVALID_PARAMS");
                }
            }

            if (entry == null)
                return Error("RES asset not found", "NOT_FOUND");

            Dictionary<string, object> result = SerializeResEntry(entry);
            result["success"] = true;
            return result;
        }

        public static object SearchChunks(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string query = (p.Value<string>("query") ?? "").Trim();
            bool modifiedOnly = p.Value<bool?>("modified_only") ?? false;
            int offset = Math.Max(0, p.Value<int?>("offset") ?? 0);
            int limit = ClampLimit(p.Value<int?>("limit") ?? DefaultLimit);

            IEnumerable<ChunkAssetEntry> source = App.AssetManager.EnumerateChunks(modifiedOnly: modifiedOnly);
            if (!string.IsNullOrEmpty(query))
            {
                source = source.Where(e =>
                    e.Id.ToString().IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (e.Name != null && e.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
            }

            List<ChunkAssetEntry> all = source.ToList();
            List<object> page = all.Skip(offset).Take(limit).Select(SerializeChunkEntry).Cast<object>().ToList();

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["total"] = all.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["returned"] = page.Count,
                ["assets"] = page
            };
        }

        public static object GetChunkEntry(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string idStr = p.Value<string>("id") ?? p.Value<string>("guid");
            if (string.IsNullOrEmpty(idStr) || !Guid.TryParse(idStr, out Guid id))
                return Error("Valid chunk id/guid required", "INVALID_PARAMS");

            ChunkAssetEntry entry = App.AssetManager.GetChunkEntry(id);
            if (entry == null)
                return Error("Chunk not found", "NOT_FOUND");

            Dictionary<string, object> result = SerializeChunkEntry(entry);
            result["success"] = true;
            return result;
        }

        public static object ListBundles(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string query = (p.Value<string>("query") ?? "").Trim();
            int offset = Math.Max(0, p.Value<int?>("offset") ?? 0);
            int limit = ClampLimit(p.Value<int?>("limit") ?? DefaultLimit);

            // EnumerateBundles walks m_bundles in order and GetBundleEntry(id) is
            // m_bundles[id], so the loop position is the bundle id. Looking it up by
            // name for every bundle made this quadratic.
            List<object> all = new List<object>();
            int bundleId = 0;
            foreach (BundleEntry be in App.AssetManager.EnumerateBundles())
            {
                int currentId = bundleId++;
                if (!string.IsNullOrEmpty(query) &&
                    (be.Name == null || be.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;

                all.Add(new Dictionary<string, object>
                {
                    ["bundle_id"] = currentId,
                    ["name"] = be.Name,
                    ["type"] = be.Type.ToString(),
                    ["added"] = be.Added,
                    ["blueprint"] = be.Blueprint?.Name,
                    ["super_bundle"] = App.AssetManager.GetSuperBundle(be.SuperBundleId)?.Name
                });
            }

            List<object> page = all.Skip(offset).Take(limit).ToList();
            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["total"] = all.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["returned"] = page.Count,
                ["bundles"] = page
            };
        }

        public static object GetBundle(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            string name = p.Value<string>("name");
            if (string.IsNullOrEmpty(name))
                return Error("name is required", "INVALID_PARAMS");

            int bundleId = ResolveBundleId(name);
            if (bundleId < 0)
                return Error("Bundle not found", "NOT_FOUND");

            BundleEntry be = App.AssetManager.GetBundleEntry(bundleId);

            // EnumerateEbx and EnumerateRes match Bundles or AddedBundles but ignore
            // RemBundles; EnumerateChunks matches Bundles only and misses AddedBundles.
            // Filter through EnumerateBundles() so the listing matches what the mod
            // writer exports.
            int offset = Math.Max(0, p.Value<int?>("offset") ?? 0);
            int limit = ClampLimit(p.Value<int?>("limit") ?? DefaultLimit);

            // Count first, serialize only the rows inside the page window.
            int ebxCount = 0, resCount = 0, chunkCount = 0;
            List<object> ebxPage = new List<object>(limit);
            List<object> resPage = new List<object>(limit);
            List<object> chunkPage = new List<object>(limit);

            foreach (EbxAssetEntry e in App.AssetManager.EnumerateEbx())
            {
                if (!e.EnumerateBundles().Contains(bundleId))
                    continue;
                int index = ebxCount++;
                if (index < offset || ebxPage.Count >= limit)
                    continue;
                ebxPage.Add(SerializeEbxEntry(e));
            }
            foreach (ResAssetEntry e in App.AssetManager.EnumerateRes())
            {
                if (!e.EnumerateBundles().Contains(bundleId))
                    continue;
                int index = resCount++;
                if (index < offset || resPage.Count >= limit)
                    continue;
                resPage.Add(SerializeResEntry(e));
            }
            foreach (ChunkAssetEntry e in App.AssetManager.EnumerateChunks())
            {
                if (!e.EnumerateBundles().Contains(bundleId))
                    continue;
                int index = chunkCount++;
                if (index < offset || chunkPage.Count >= limit)
                    continue;
                chunkPage.Add(SerializeChunkEntry(e));
            }

            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["name"] = be.Name,
                ["type"] = be.Type.ToString(),
                ["super_bundle"] = App.AssetManager.GetSuperBundle(be.SuperBundleId)?.Name,
                ["ebx_count"] = ebxCount,
                ["res_count"] = resCount,
                ["chunk_count"] = chunkCount,
                ["offset"] = offset,
                ["limit"] = limit,
                ["ebx_returned"] = ebxPage.Count,
                ["res_returned"] = resPage.Count,
                ["chunks_returned"] = chunkPage.Count,
                ["truncated"] = ebxCount > offset + ebxPage.Count
                    || resCount > offset + resPage.Count
                    || chunkCount > offset + chunkPage.Count,
                ["ebx"] = ebxPage,
                ["res"] = resPage,
                ["chunks"] = chunkPage
            };
        }

        public static object GetAssetDependencies(JObject p)
        {
            if (App.AssetManager == null)
                return Error("AssetManager not ready", "NOT_READY");

            EbxAssetEntry entry = ResolveEbxEntry(p.Value<string>("name"), p.Value<string>("guid"));
            if (entry == null)
                return Error("EBX asset not found", "NOT_FOUND");

            try
            {
                EbxAsset asset = App.AssetManager.GetEbx(entry);
                if (asset == null)
                    return Error("Failed to load EBX data", "LOAD_FAILED");

                bool recursive = p.Value<bool?>("recursive") ?? false;
                bool compact = p.Value<bool?>("compact") ?? recursive;
                int maxNodes = p.Value<int?>("max_nodes") ?? (recursive ? 200 : 2000);
                if (maxNodes < 1) maxNodes = 1;
                int offset = Math.Max(0, p.Value<int?>("offset") ?? 0);
                int limit = ClampLimit(p.Value<int?>("limit") ?? 200);

                List<object> deps = new List<object>();

                foreach (AssetEntry linked in entry.LinkedAssets)
                    deps.Add(compact
                        ? (object)new Dictionary<string, object>
                        {
                            ["linked"] = linked.Name,
                            ["linked_type"] = linked.Type,
                            ["depth"] = 0
                        }
                        : SerializeAssetEntry(linked));

                HashSet<Guid> seen = new HashSet<Guid> { entry.Guid };
                int depth = 1;
                int missing = 0;
                List<Guid> frontier = new List<Guid>();
                frontier.AddRange(entry.EnumerateDependencies());
                frontier.AddRange(asset.Dependencies);

                bool truncated = false;
                while (frontier.Count > 0)
                {
                    List<Guid> next = new List<Guid>();
                    foreach (Guid fileGuid in frontier)
                    {
                        if (!seen.Add(fileGuid))
                            continue;

                        if (deps.Count >= maxNodes)
                        {
                            truncated = true;
                            break;
                        }

                        EbxAssetEntry dep = App.AssetManager.GetEbxEntry(fileGuid);
                        if (dep != null)
                        {
                            if (compact)
                            {
                                deps.Add(new Dictionary<string, object>
                                {
                                    ["name"] = dep.Name,
                                    ["type"] = dep.Type,
                                    ["depth"] = depth
                                });
                            }
                            else
                            {
                                Dictionary<string, object> row = SerializeEbxEntry(dep);
                                row["depth"] = depth;
                                deps.Add(row);
                            }

                            if (recursive)
                            {
                                next.AddRange(dep.EnumerateDependencies());
                                EbxAsset depAsset;
                                try { depAsset = App.AssetManager.GetEbx(dep); }
                                catch { depAsset = null; }
                                if (depAsset != null)
                                    next.AddRange(depAsset.Dependencies);
                            }
                        }
                        else
                        {
                            missing++;
                            deps.Add(new Dictionary<string, object>
                            {
                                ["guid"] = fileGuid.ToString(),
                                ["missing"] = true,
                                ["depth"] = depth
                            });
                        }
                    }
                    if (truncated || !recursive)
                        break;
                    frontier = next;
                    depth++;
                }

                List<object> page = deps.Skip(offset).Take(limit).ToList();
                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["name"] = entry.Name,
                    ["guid"] = entry.Guid.ToString(),
                    ["recursive"] = recursive,
                    ["compact"] = compact,
                    ["total"] = deps.Count,
                    ["offset"] = offset,
                    ["limit"] = limit,
                    ["returned"] = page.Count,
                    ["missing_count"] = missing,
                    ["max_nodes"] = maxNodes,
                    ["depth_reached"] = depth,
                    ["truncated"] = truncated || deps.Count > offset + page.Count,
                    ["dependencies"] = page
                };
            }
            catch (Exception ex)
            {
                return Error(ex.Message, "DEPS_FAILED");
            }
        }

        // ---- helpers (shared with edit handlers) ----

        // Bundle names keep the case they were indexed with ("Win32/...", "Gameplay/..."),
        // while callers pass whatever the client typed. Match exactly first, then fall
        // back to a case-insensitive scan.
        internal static int ResolveBundleId(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || App.AssetManager == null)
                return -1;

            name = name.Trim();
            int bid = App.AssetManager.GetBundleId(name);
            if (bid >= 0)
                return bid;

            int index = 0;
            foreach (BundleEntry be in App.AssetManager.EnumerateBundles())
            {
                int currentId = index++;
                if (string.Equals(be.Name, name, StringComparison.OrdinalIgnoreCase))
                    return currentId;
            }

            return -1;
        }

        // A membership removed by AdvancedBundleEditorPlugin lands in RemBundles.
        // AssetEntry.AddToBundle then sees IsInBundle == true and returns false
        // without clearing the tombstone, so the asset can never come back.
        internal static bool AddToBundleExportable(AssetEntry entry, int bid)
        {
            if (entry.RemBundles.Contains(bid))
            {
                entry.RemBundles.Remove(bid);
                entry.IsDirty = true;
            }
            return entry.AddToBundle(bid);
        }

        internal static EbxAssetEntry ResolveEbxEntry(string name, string guidStr)
        {
            if (!string.IsNullOrEmpty(guidStr) && Guid.TryParse(guidStr, out Guid guid))
            {
                EbxAssetEntry byGuid = App.AssetManager.GetEbxEntry(guid);
                if (byGuid != null)
                    return byGuid;
            }

            if (!string.IsNullOrEmpty(name))
                return App.AssetManager.GetEbxEntry(name);

            return null;
        }

        internal static Dictionary<string, object> SerializeEbxEntry(EbxAssetEntry entry)
        {
            if (entry == null)
                return null;

            return new Dictionary<string, object>
            {
                ["asset_type"] = "ebx",
                ["name"] = entry.Name,
                ["type"] = entry.Type,
                ["guid"] = entry.Guid.ToString(),
                ["is_dirty"] = entry.IsDirty,
                ["is_added"] = entry.IsAdded,
                // Added assets have no original ResourceEntry, so Size reads 0 and
                // looks like an empty asset. Report null instead of a misleading 0.
                ["size"] = entry.IsAdded ? (object)null : entry.Size
            };
        }

        internal static Dictionary<string, object> SerializeResEntry(ResAssetEntry entry)
        {
            if (entry == null)
                return null;

            return new Dictionary<string, object>
            {
                ["asset_type"] = "res",
                ["name"] = entry.Name,
                ["type"] = entry.Type,
                ["res_rid"] = entry.ResRid.ToString(),
                ["res_type"] = entry.ResType,
                ["is_dirty"] = entry.IsDirty,
                ["is_added"] = entry.IsAdded,
                ["size"] = entry.IsAdded ? (object)null : entry.Size
            };
        }

        internal static Dictionary<string, object> SerializeChunkEntry(ChunkAssetEntry entry)
        {
            if (entry == null)
                return null;

            return new Dictionary<string, object>
            {
                ["asset_type"] = "chunk",
                ["name"] = entry.Name,
                ["id"] = entry.Id.ToString(),
                ["is_dirty"] = entry.IsDirty,
                ["is_added"] = entry.IsAdded,
                ["size"] = entry.IsAdded ? (object)null : entry.Size,
                ["logical_offset"] = entry.LogicalOffset,
                ["logical_size"] = entry.LogicalSize
            };
        }

        internal static Dictionary<string, object> SerializeAssetEntry(AssetEntry entry)
        {
            if (entry == null)
                return null;
            if (entry is EbxAssetEntry ebx)
                return SerializeEbxEntry(ebx);
            if (entry is ResAssetEntry res)
                return SerializeResEntry(res);
            if (entry is ChunkAssetEntry chunk)
                return SerializeChunkEntry(chunk);

            return new Dictionary<string, object>
            {
                ["asset_type"] = entry.AssetType,
                ["name"] = entry.Name,
                ["type"] = entry.Type,
                ["is_modified"] = entry.IsModified,
                ["is_dirty"] = entry.IsDirty
            };
        }

        /// <summary>
        /// Frosty stores vanilla membership in Bundles, editor-added ones in AddedBundles,
        /// and editor-removed ones in RemBundles. The Properties Bundles tab uses all three.
        /// </summary>
        internal static void AttachBundleInfo(Dictionary<string, object> result, AssetEntry entry)
        {
            if (result == null || entry == null || App.AssetManager == null)
                return;

            result["bundles"] = ResolveBundleNames(entry.EnumerateBundles());
            result["original_bundles"] = ResolveBundleNames(entry.Bundles);
            result["added_bundles"] = ResolveBundleNames(entry.AddedBundles);
            result["removed_bundles"] = ResolveBundleNames(entry.RemBundles);
        }

        internal static List<string> ResolveBundleNames(IEnumerable<int> ids)
        {
            List<string> names = new List<string>();
            if (ids == null || App.AssetManager == null)
                return names;

            foreach (int id in ids)
            {
                BundleEntry be = App.AssetManager.GetBundleEntry(id);
                names.Add(be?.Name ?? id.ToString());
            }
            return names;
        }

        internal static Dictionary<string, object> Error(string message, string code)
        {
            return new Dictionary<string, object>
            {
                ["success"] = false,
                ["error"] = message,
                ["error_code"] = code
            };
        }

        // A caller passing 0 or a negative limit is asking for no rows (usually to
        // read only the totals); returning one row instead hides that intent.
        internal static int ClampLimit(int limit)
        {
            if (limit < 1)
                return 0;
            if (limit > MaxLimit)
                return MaxLimit;
            return limit;
        }

        // Clears the dirty flag on entries that have no remaining modification.
        // Removing the last bundle membership or reverting data can leave the
        // flag raised even though IsModified is already false.
        internal static void ClearStaleDirty(AssetEntry entry)
        {
            ClearStaleDirty(entry, new HashSet<AssetEntry>());
        }

        private static void ClearStaleDirty(AssetEntry entry, HashSet<AssetEntry> visited)
        {
            if (entry == null || !visited.Add(entry))
                return;
            if (!entry.IsModified)
                entry.IsDirty = false;
            if (entry.LinkedAssets != null)
            {
                foreach (AssetEntry linked in entry.LinkedAssets)
                    ClearStaleDirty(linked, visited);
            }
        }

        internal static T InvokeOnUi<T>(Func<T> func)
        {
            Dispatcher dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
                return func();
            return dispatcher.Invoke(func);
        }

        internal static void InvokeOnUi(Action action)
        {
            Dispatcher dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return;
            }
            dispatcher.Invoke(action);
        }
    }
}
