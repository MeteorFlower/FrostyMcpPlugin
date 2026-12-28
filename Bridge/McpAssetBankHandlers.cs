using Frosty.Core;
using FrostySdk;
using FrostySdk.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace FrostyMcpPlugin.Bridge
{
    /// <summary>
    /// Bridge to AssetBankPlugin's public API. The plugin is optional and is not
    /// referenced at compile time; every call is resolved through reflection so
    /// the same assembly works against the BfN fork and the legacy 1.0.6.3 plugin.
    /// </summary>
    internal static class McpAssetBankHandlers
    {
        private const int DefaultLimit = 200;
        private const int MaxListLimit = 2000;
        private const uint ActorControllerTypeHash = 0xBA67EA60;

        private sealed class BankContext
        {
            public string Id;
            public string SourceKind;
            public string SourceName;
            public string SourceGuid;
            public string ResName;
            public ulong? ResRid;
            public Guid? ChunkId;
            public int BundleId;
            public byte[] Bytes;
            public object Bank;
            public string Variant;
            public bool BigEndian;
            public HashSet<Guid> DirtyIds = new HashSet<Guid>();
            public List<Guid> DirtyOrder = new List<Guid>();
            public bool BytesDirty;
        }

        private sealed class PathSegment
        {
            public bool IsIndex;
            public int Index;
            public string Key;
        }

        private sealed class BankSource
        {
            public byte[] Bytes;
            public int BundleId;
            public string SourceName;
            public string SourceGuid;
            public string ResName;
            public ulong? ResRid;
            public Guid? ChunkId;
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<string, BankContext> Contexts =
            new Dictionary<string, BankContext>(StringComparer.OrdinalIgnoreCase);
        private static string _currentId;
        private static int _nextContext;

        // ---- plugin presence and capability probes ----

        private static Type FindType(string fullName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = asm.GetType(fullName, false);
                if (t != null)
                    return t;
            }
            return null;
        }

        private static bool IsPluginLoaded()
        {
            return FindType("AssetBankPlugin.Ant.AntAsset") != null;
        }

        private static string VariantName()
        {
            if (FindType("AssetBankPlugin.Formats.Bank") != null &&
                FindType("AssetBankPlugin.Import.DynamicDat2Serializer") != null)
                return "bfn";
            if (FindType("AssetBankPlugin.GenericData.Bank") != null)
                return "legacy";
            return IsPluginLoaded() ? "unknown" : "";
        }

        public static Dictionary<string, object> CapabilitiesSummary()
        {
            if (!IsPluginLoaded())
            {
                return new Dictionary<string, object>
                {
                    ["loaded"] = false
                };
            }

            string variant = VariantName();
            return new Dictionary<string, object>
            {
                ["loaded"] = true,
                ["variant"] = variant,
                ["read_banks"] = true,
                ["export_animations"] = true,
                ["export_smd"] = FindType("AssetBankPlugin.Export.AnimationExporterSMD") != null,
                ["write_properties"] = variant == "bfn",
                ["save_bank"] = variant == "bfn",
                ["duplicate_asset"] = variant == "bfn",
                ["import_animation"] = variant == "bfn" && FindType("AssetBankPlugin.Import.AnimationImporter") != null,
                ["edit_anim_assets"] = variant == "bfn",
                ["load_contextual_banks"] = FindType("AssetBankPlugin.AntStateAssetDefinition")?.GetMethod(
                    "LoadContextualBanks", BindingFlags.Public | BindingFlags.Static) != null
            };
        }

        private static Dictionary<string, object> Err(string message, string code)
        {
            return new Dictionary<string, object>
            {
                ["success"] = false,
                ["error"] = message,
                ["error_code"] = code
            };
        }

        private static Exception Unwrap(Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null)
                ex = ex.InnerException;
            return ex;
        }

        // ---- reflection helpers ----

        private static bool TryGetMember(object obj, string name, out object value)
        {
            value = null;
            if (obj == null)
                return false;

            for (Type t = obj.GetType(); t != null; t = t.BaseType)
            {
                PropertyInfo pi = t.GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (pi != null && pi.GetIndexParameters().Length == 0)
                {
                    value = pi.GetValue(obj, null);
                    return true;
                }

                FieldInfo fi = t.GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (fi != null)
                {
                    value = fi.GetValue(obj);
                    return true;
                }
            }
            return false;
        }

        private static object GetMember(object obj, string name)
        {
            object value;
            TryGetMember(obj, name, out value);
            return value;
        }

        private static void SetMember(object obj, string name, object value)
        {
            if (obj == null)
                throw new InvalidOperationException("Cannot set " + name + " on a null object");

            for (Type t = obj.GetType(); t != null; t = t.BaseType)
            {
                PropertyInfo pi = t.GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (pi != null && pi.GetIndexParameters().Length == 0)
                {
                    if (!pi.CanWrite)
                        throw new InvalidOperationException("Property is read-only: " + name);
                    pi.SetValue(obj, value, null);
                    return;
                }

                FieldInfo fi = t.GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (fi != null)
                {
                    fi.SetValue(obj, value);
                    return;
                }
            }
            throw new InvalidOperationException("Member not found: " + name);
        }

        private static object InvokeMethod(object target, string name, object[] args)
        {
            if (target == null)
                throw new InvalidOperationException("Cannot call " + name + " on a null object");
            args = args ?? new object[0];

            foreach (MethodInfo mi in target.GetType().GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (mi.Name != name)
                    continue;
                ParameterInfo[] ps = mi.GetParameters();
                if (ps.Length != args.Length)
                    continue;
                bool match = true;
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] != null && !ps[i].ParameterType.IsInstanceOfType(args[i]))
                    {
                        match = false;
                        break;
                    }
                }
                if (!match)
                    continue;
                try
                {
                    return mi.Invoke(target, args);
                }
                catch (TargetInvocationException ex)
                {
                    throw Unwrap(ex);
                }
            }
            throw new MissingMethodException(target.GetType().FullName, name);
        }

        private static object InvokeStatic(Type type, string name, object[] args)
        {
            if (type == null)
                throw new InvalidOperationException("Missing type for static method " + name);
            args = args ?? new object[0];

            foreach (MethodInfo mi in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (mi.Name != name)
                    continue;
                ParameterInfo[] ps = mi.GetParameters();
                if (ps.Length != args.Length)
                    continue;
                bool match = true;
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] != null && !ps[i].ParameterType.IsInstanceOfType(args[i]))
                    {
                        match = false;
                        break;
                    }
                }
                if (!match)
                    continue;
                try
                {
                    return mi.Invoke(null, args);
                }
                catch (TargetInvocationException ex)
                {
                    throw Unwrap(ex);
                }
            }
            throw new MissingMethodException(type.FullName, name);
        }

        private static object GetStaticMember(Type type, string name)
        {
            if (type == null)
                return null;
            for (Type t = type; t != null; t = t.BaseType)
            {
                FieldInfo fi = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (fi != null)
                    return fi.GetValue(null);
                PropertyInfo pi = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (pi != null && pi.GetIndexParameters().Length == 0)
                    return pi.GetValue(null, null);
            }
            return null;
        }

        private static IEnumerable<KeyValuePair<object, object>> EnumerateDictionary(object dict)
        {
            IEnumerable en = dict as IEnumerable;
            if (en == null)
                yield break;

            foreach (object item in en)
            {
                if (item == null)
                    continue;
                Type t = item.GetType();
                PropertyInfo kp = t.GetProperty("Key");
                PropertyInfo vp = t.GetProperty("Value");
                if (kp == null || vp == null)
                    continue;
                yield return new KeyValuePair<object, object>(kp.GetValue(item, null), vp.GetValue(item, null));
            }
        }

        private static bool TryDictionaryLookup(object dict, object key, out object value)
        {
            value = null;
            if (dict == null || key == null)
                return false;

            IDictionary idict = dict as IDictionary;
            if (idict != null)
            {
                try
                {
                    if (!idict.Contains(key))
                        return false;
                    value = idict[key];
                    return true;
                }
                catch
                {
                    // Fall through to the generic enumeration path.
                }
            }

            foreach (KeyValuePair<object, object> kv in EnumerateDictionary(dict))
            {
                if (Equals(kv.Key, key))
                {
                    value = kv.Value;
                    return true;
                }
            }
            return false;
        }

        private static int DictionaryCount(object dict)
        {
            IDictionary idict = dict as IDictionary;
            if (idict != null)
                return idict.Count;
            int count = 0;
            foreach (KeyValuePair<object, object> _ in EnumerateDictionary(dict))
                count++;
            return count;
        }

        private static Type AntRefTableType()
        {
            return FindType("AssetBankPlugin.Ant.AntRefTable");
        }

        private static object GetRefsObject()
        {
            return GetStaticMember(AntRefTableType(), "Refs");
        }

        private static object GetInternalRefsObject()
        {
            return GetStaticMember(AntRefTableType(), "InternalRefs");
        }

        private static bool TryGetRef(Guid id, out object asset)
        {
            asset = null;
            if (id == Guid.Empty)
                return false;

            object refs = GetRefsObject();
            if (TryDictionaryLookup(refs, id, out asset) && asset != null)
                return true;

            object internalRefs = GetInternalRefsObject();
            object mapped;
            if (TryDictionaryLookup(internalRefs, id, out mapped) && mapped is Guid)
            {
                Guid internalId = (Guid)mapped;
                if (internalId != Guid.Empty && internalId != id &&
                    TryDictionaryLookup(refs, internalId, out asset) && asset != null)
                    return true;
            }

            asset = null;
            return false;
        }

        private static List<KeyValuePair<Guid, object>> RefSnapshot()
        {
            var list = new List<KeyValuePair<Guid, object>>();
            foreach (KeyValuePair<object, object> kv in EnumerateDictionary(GetRefsObject()))
            {
                if (kv.Key is Guid)
                    list.Add(new KeyValuePair<Guid, object>((Guid)kv.Key, kv.Value));
            }
            return list;
        }

        private static string GetAssetType(object asset)
        {
            object t;
            if (TryGetMember(asset, "AssetType", out t) && t is string && !string.IsNullOrEmpty((string)t))
                return (string)t;
            return asset?.GetType().Name ?? "";
        }

        private static string GetAssetName(object asset)
        {
            object n;
            if (TryGetMember(asset, "Name", out n) && n != null)
                return n.ToString();
            return "";
        }

        private static Guid GetAssetId(object asset)
        {
            object id;
            if (TryGetMember(asset, "ID", out id) && id is Guid)
                return (Guid)id;
            return Guid.Empty;
        }

        private static Dictionary<string, object> GetRawData(object asset)
        {
            object raw;
            if (TryGetMember(asset, "RawData", out raw))
                return raw as Dictionary<string, object>;
            return null;
        }

        private static IDictionary GetDataNames(object bank)
        {
            return GetMember(bank, "DataNames") as IDictionary;
        }

        private static string DataNameForId(BankContext ctx, Guid id)
        {
            foreach (KeyValuePair<object, object> kv in EnumerateDictionary(GetDataNames(ctx.Bank)))
            {
                if (kv.Value is Guid && (Guid)kv.Value == id)
                    return kv.Key as string ?? kv.Key?.ToString();
            }
            return null;
        }

        private static bool TryExtractGuid(object val, out Guid guid)
        {
            guid = Guid.Empty;
            if (val == null)
                return false;
            if (val is Guid)
            {
                guid = (Guid)val;
                return true;
            }
            if (val is string)
            {
                string s = ((string)val).Trim();
                if (s.Length == 0)
                    return false;
                if (Guid.TryParse(s, out guid))
                    return true;
                if (s.Length == 16 && ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong key))
                {
                    guid = KeyToGuid(key);
                    return true;
                }
                return false;
            }
            if (val is ulong)
            {
                guid = KeyToGuid((ulong)val);
                return true;
            }
            if (val is long && (long)val >= 0)
            {
                guid = KeyToGuid((ulong)(long)val);
                return true;
            }
            return false;
        }

        private static ulong GuidToKey(Guid g)
        {
            return BitConverter.ToUInt64(g.ToByteArray(), 0);
        }

        private static Guid KeyToGuid(ulong key)
        {
            byte[] bytes = new byte[16];
            BitConverter.GetBytes(key).CopyTo(bytes, 0);
            return new Guid(bytes);
        }

        private static string TypeLabel(object value)
        {
            if (value == null)
                return "Null";
            return TypeLabel(value.GetType());
        }

        private static string TypeLabel(Type t)
        {
            if (t == null)
                return "Unknown";
            if (t == typeof(bool)) return "Boolean";
            if (t == typeof(sbyte)) return "SByte";
            if (t == typeof(byte)) return "Byte";
            if (t == typeof(short)) return "Int16";
            if (t == typeof(ushort)) return "UInt16";
            if (t == typeof(int)) return "Int32";
            if (t == typeof(uint)) return "UInt32";
            if (t == typeof(long)) return "Int64";
            if (t == typeof(ulong)) return "UInt64";
            if (t == typeof(float)) return "Single";
            if (t == typeof(double)) return "Double";
            if (t == typeof(decimal)) return "Decimal";
            if (t == typeof(string)) return "String";
            if (t == typeof(Guid)) return "Guid";
            if (t.IsArray) return TypeLabel(t.GetElementType()) + "[]";
            if (typeof(IDictionary).IsAssignableFrom(t)) return "Dictionary";
            return t.Name;
        }

        private static object ToJsonValue(object value, int maxItems, int depth)
        {
            if (value == null)
                return null;
            if (depth > 24)
                return "<max-depth>";

            if (value is string || value is bool)
                return value;
            if (value is char)
                return value.ToString();
            if (value is sbyte || value is byte || value is short || value is ushort ||
                value is int || value is uint || value is long || value is ulong ||
                value is decimal)
                return value;
            if (value is float)
            {
                float f = (float)value;
                if (float.IsNaN(f) || float.IsInfinity(f))
                    return f.ToString(CultureInfo.InvariantCulture);
                return f;
            }
            if (value is double)
            {
                double d = (double)value;
                if (double.IsNaN(d) || double.IsInfinity(d))
                    return d.ToString(CultureInfo.InvariantCulture);
                return d;
            }
            if (value is Guid)
                return ((Guid)value).ToString();
            if (value is JToken)
                return ((JToken)value).DeepClone();

            IDictionary dict = value as IDictionary;
            if (dict != null)
            {
                var result = new Dictionary<string, object>();
                foreach (KeyValuePair<object, object> kv in EnumerateDictionary(dict))
                    result[Convert.ToString(kv.Key, CultureInfo.InvariantCulture)] = ToJsonValue(kv.Value, maxItems, depth + 1);
                return result;
            }

            if (value is Array)
            {
                Array arr = (Array)value;
                bool truncated = maxItems >= 0 && arr.Length > maxItems;
                int count = truncated ? maxItems : arr.Length;
                var items = new List<object>(count);
                for (int i = 0; i < count; i++)
                    items.Add(ToJsonValue(arr.GetValue(i), maxItems, depth + 1));
                if (!truncated)
                    return items;
                return new Dictionary<string, object>
                {
                    ["__array__"] = true,
                    ["element_type"] = TypeLabel(arr.GetType().GetElementType()),
                    ["length"] = arr.Length,
                    ["items"] = items
                };
            }

            IEnumerable en = value as IEnumerable;
            if (en != null)
            {
                var items = new List<object>();
                bool truncated = false;
                foreach (object item in en)
                {
                    if (maxItems >= 0 && items.Count >= maxItems)
                    {
                        truncated = true;
                        break;
                    }
                    items.Add(ToJsonValue(item, maxItems, depth + 1));
                }
                if (!truncated)
                    return items;
                return new Dictionary<string, object>
                {
                    ["__array__"] = true,
                    ["element_type"] = "Object",
                    ["length"] = items.Count,
                    ["items"] = items
                };
            }

            return value.ToString();
        }

        private static int ClampLimit(int limit)
        {
            if (limit < 0)
                return 0;
            if (limit > MaxListLimit)
                return MaxListLimit;
            return limit;
        }

        // ---- context and bank parsing ----

        private static bool TryGetContext(JObject p, out BankContext ctx, out Dictionary<string, object> error)
        {
            ctx = null;
            error = null;
            if (!IsPluginLoaded())
            {
                error = Err("AssetBankPlugin is not loaded in this editor", "PLUGIN_MISSING");
                return false;
            }
            if (App.AssetManager == null)
            {
                error = Err("AssetManager not ready", "NOT_READY");
                return false;
            }

            string id = p.Value<string>("bank_id");
            lock (Sync)
            {
                if (string.IsNullOrEmpty(id))
                    id = _currentId;
                if (string.IsNullOrEmpty(id) || !Contexts.TryGetValue(id, out ctx))
                {
                    error = Err("No loaded bank context; call assetbank_load first (or pass bank_id)", "NO_BANK");
                    return false;
                }
            }
            return true;
        }

        private static void ParseBank(byte[] bytes, int bundleId, out object bank, out string variant)
        {
            Type bankType = FindType("AssetBankPlugin.Formats.Bank");
            variant = "bfn";
            if (bankType == null)
            {
                bankType = FindType("AssetBankPlugin.GenericData.Bank");
                variant = "legacy";
            }
            if (bankType == null)
                throw new InvalidOperationException("AssetBankPlugin Bank type is not loaded");

            try
            {
                using (NativeReader reader = new NativeReader(new MemoryStream(bytes)))
                {
                    bank = Activator.CreateInstance(bankType,
                        BindingFlags.Public | BindingFlags.Instance, null,
                        new object[] { reader, bundleId }, CultureInfo.InvariantCulture);
                }
            }
            catch (TargetInvocationException ex)
            {
                throw Unwrap(ex);
            }
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            if (stream == null)
                return null;
            using (stream)
            using (MemoryStream ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static int FirstBundleId(object entry)
        {
            object bundles;
            if (!TryGetMember(entry, "Bundles", out bundles))
                return 0;
            IEnumerable en = bundles as IEnumerable;
            if (en == null)
                return 0;
            foreach (object b in en)
                return Convert.ToInt32(b, CultureInfo.InvariantCulture);
            return 0;
        }

        private static bool TryReadRootGuidProperty(object root, string member, out Guid value)
        {
            value = Guid.Empty;
            try
            {
                dynamic d = root;
                object raw = null;
                if (member == "StreamingGuid")
                    raw = d.StreamingGuid;
                else
                    return false;
                if (raw is Guid)
                {
                    value = (Guid)raw;
                    return true;
                }
                if (raw != null && Guid.TryParse(raw.ToString(), out Guid parsed))
                {
                    value = parsed;
                    return true;
                }
            }
            catch
            {
                // The EBX root has no such member.
            }
            return false;
        }

        private static bool TryReadRootResource(object root, out ulong rid)
        {
            rid = 0;
            try
            {
                dynamic d = root;
                object raw = d.AssetBankResource;
                if (raw == null)
                    return false;
                rid = Convert.ToUInt64(raw, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static BankSource ReadBankSourceFromEbx(object entry)
        {
            if (entry == null)
                throw new InvalidOperationException("EBX asset not found");

            dynamic dynamicEntry = entry;
            object ebx = App.AssetManager.GetEbx(dynamicEntry);
            if (ebx == null)
                throw new InvalidOperationException("Failed to load EBX data");
            object root = GetMember(ebx, "RootObject");

            var source = new BankSource
            {
                SourceName = Convert.ToString(GetMember(entry, "Name"), CultureInfo.InvariantCulture),
                SourceGuid = Convert.ToString(GetMember(entry, "Guid"), CultureInfo.InvariantCulture)
            };

            Guid streamingGuid;
            if (TryReadRootGuidProperty(root, "StreamingGuid", out streamingGuid) && streamingGuid != Guid.Empty)
            {
                var chunk = App.AssetManager.GetChunkEntry(streamingGuid);
                if (chunk == null)
                    throw new InvalidOperationException("Chunk not found: " + streamingGuid);
                source.Bytes = ReadAllBytes(App.AssetManager.GetChunk(chunk));
                source.BundleId = FirstBundleId(chunk);
                source.ChunkId = streamingGuid;
            }
            else
            {
                ulong rid;
                dynamic res = null;
                if (TryReadRootResource(root, out rid) && rid != 0)
                {
                    res = App.AssetManager.GetResEntry(rid);
                    source.ResRid = rid;
                }
                if (res == null)
                {
                    string entryName = Convert.ToString(GetMember(entry, "Name"), CultureInfo.InvariantCulture);
                    res = App.AssetManager.GetResEntry(entryName);
                }
                if (res == null)
                    throw new InvalidOperationException("Bank RES asset not found for " + source.SourceName);
                source.ResName = Convert.ToString(GetMember(res, "Name"), CultureInfo.InvariantCulture);
                source.ResRid = Convert.ToUInt64(GetMember(res, "ResRid"), CultureInfo.InvariantCulture);
                source.Bytes = ReadAllBytes(App.AssetManager.GetRes(res));
                source.BundleId = FirstBundleId(res);
                source.ChunkId = null;
            }

            if (source.Bytes == null || source.Bytes.Length == 0)
                throw new InvalidOperationException("Bank stream is empty for " + source.SourceName);
            return source;
        }

        private static dynamic ResolveResEntry(string name, string guidText)
        {
            if (!string.IsNullOrEmpty(guidText) && ulong.TryParse(guidText, out ulong rid))
            {
                dynamic byRid = App.AssetManager.GetResEntry(rid);
                if (byRid != null)
                    return byRid;
            }
            if (!string.IsNullOrEmpty(name))
                return App.AssetManager.GetResEntry(name);
            return null;
        }

        private static BankSource ReadBankSourceFromRes(string name, string ridText)
        {
            dynamic res = ResolveResEntry(name, ridText);
            if (res == null)
                throw new InvalidOperationException("RES asset not found");

            return new BankSource
            {
                SourceName = Convert.ToString(GetMember(res, "Name"), CultureInfo.InvariantCulture),
                ResName = Convert.ToString(GetMember(res, "Name"), CultureInfo.InvariantCulture),
                ResRid = Convert.ToUInt64(GetMember(res, "ResRid"), CultureInfo.InvariantCulture),
                Bytes = ReadAllBytes(App.AssetManager.GetRes(res)),
                BundleId = FirstBundleId(res)
            };
        }

        private static BankSource ReadBankSourceFromChunk(string name, string guidText)
        {
            string text = !string.IsNullOrEmpty(guidText) ? guidText : name;
            if (!Guid.TryParse(text, out Guid chunkId))
                throw new InvalidOperationException("Chunk GUID is invalid: " + text);
            var chunk = App.AssetManager.GetChunkEntry(chunkId);
            if (chunk == null)
                throw new InvalidOperationException("Chunk not found: " + text);

            return new BankSource
            {
                SourceName = chunkId.ToString(),
                ChunkId = chunkId,
                Bytes = ReadAllBytes(App.AssetManager.GetChunk(chunk)),
                BundleId = FirstBundleId(chunk)
            };
        }

        private static Dictionary<string, object> Overview(BankContext ctx)
        {
            object classes = null;
            if (ctx.Variant == "bfn")
                classes = GetMember(ctx.Bank, "Classes2");
            if (classes == null)
                classes = GetMember(ctx.Bank, "Classes");
            object dataNames = GetDataNames(ctx.Bank);

            var dirtyIds = new List<string>();
            foreach (Guid id in ctx.DirtyIds)
                dirtyIds.Add(id.ToString());

            return new Dictionary<string, object>
            {
                ["bank_id"] = ctx.Id,
                ["source_kind"] = ctx.SourceKind,
                ["source_name"] = ctx.SourceName ?? "",
                ["source_guid"] = ctx.SourceGuid ?? "",
                ["res_name"] = ctx.ResName,
                ["res_rid"] = ctx.ResRid.HasValue ? ctx.ResRid.Value.ToString(CultureInfo.InvariantCulture) : null,
                ["chunk_id"] = ctx.ChunkId.HasValue ? ctx.ChunkId.Value.ToString() : null,
                ["bundle_id"] = ctx.BundleId,
                ["byte_count"] = ctx.Bytes != null ? ctx.Bytes.Length : 0,
                ["big_endian"] = ctx.BigEndian,
                ["variant"] = ctx.Variant,
                ["asset_count"] = DictionaryCount(dataNames),
                ["class_count"] = DictionaryCount(classes),
                ["dirty_asset_count"] = ctx.DirtyIds.Count,
                ["dirty_asset_ids"] = dirtyIds,
                ["bytes_pending_write"] = ctx.BytesDirty,
                ["write_supported"] = ctx.Variant == "bfn"
            };
        }

        // ---- tools: loading ----

        public static object Load(JObject p)
        {
            if (!IsPluginLoaded())
                return Err("AssetBankPlugin is not loaded in this editor", "PLUGIN_MISSING");
            if (App.AssetManager == null)
                return Err("AssetManager not ready", "NOT_READY");

            string kind = (p.Value<string>("kind") ?? "ebx").Trim().ToLowerInvariant();
            string name = p.Value<string>("name") ?? "";
            string guid = p.Value<string>("guid") ?? "";
            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(guid))
                return Err("name or guid is required", "INVALID_PARAMS");

            try
            {
                BankSource source;
                if (kind == "ebx")
                {
                    var entry = McpHandlers.ResolveEbxEntry(name, guid);
                    if (entry == null)
                        return Err("EBX asset not found", "NOT_FOUND");
                    source = ReadBankSourceFromEbx(entry);
                }
                else if (kind == "res")
                {
                    source = ReadBankSourceFromRes(name, guid);
                }
                else if (kind == "chunk")
                {
                    source = ReadBankSourceFromChunk(name, guid);
                }
                else
                {
                    return Err("kind must be ebx, res or chunk", "INVALID_PARAMS");
                }

                object bank;
                string variant;
                ParseBank(source.Bytes, source.BundleId, out bank, out variant);

                var ctx = new BankContext
                {
                    Id = "bank" + (++_nextContext).ToString(CultureInfo.InvariantCulture),
                    SourceKind = kind,
                    SourceName = source.SourceName,
                    SourceGuid = source.SourceGuid,
                    ResName = source.ResName,
                    ResRid = source.ResRid,
                    ChunkId = source.ChunkId,
                    BundleId = source.BundleId,
                    Bytes = source.Bytes,
                    Bank = bank,
                    Variant = variant,
                    BigEndian = DetectBigEndian(source.Bytes)
                };

                lock (Sync)
                {
                    Contexts[ctx.Id] = ctx;
                    _currentId = ctx.Id;
                }

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["bank"] = Overview(ctx),
                    ["antref_count"] = RefSnapshot().Count
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "LOAD_FAILED");
            }
        }

        public static object ListLoaded(JObject p)
        {
            lock (Sync)
            {
                var list = new List<Dictionary<string, object>>();
                foreach (KeyValuePair<string, BankContext> kv in Contexts)
                {
                    Dictionary<string, object> o = Overview(kv.Value);
                    o["is_current"] = kv.Key == _currentId;
                    list.Add(o);
                }
                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["current_bank_id"] = _currentId,
                    ["banks"] = list
                };
            }
        }

        public static object Close(JObject p)
        {
            lock (Sync)
            {
                string id = p.Value<string>("bank_id");
                if (string.IsNullOrEmpty(id))
                    id = _currentId;
                if (string.IsNullOrEmpty(id) || !Contexts.ContainsKey(id))
                    return Err("Loaded bank not found", "NOT_FOUND");

                Contexts.Remove(id);
                if (_currentId == id)
                    _currentId = Contexts.Count > 0 ? Contexts.Keys.Last() : null;
                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["closed_bank_id"] = id,
                    ["current_bank_id"] = _currentId
                };
            }
        }

        // ---- tools: inspection ----

        private static Dictionary<Guid, string> BuildControllerMap()
        {
            var map = new Dictionary<Guid, string>();
            foreach (KeyValuePair<Guid, object> kv in RefSnapshot())
            {
                object asset = kv.Value;
                string type = GetAssetType(asset);
                string controllerName = GetAssetName(asset);

                if (type == "ClipControllerAsset")
                {
                    object animVal;
                    if (TryGetMember(asset, "Anim", out animVal))
                    {
                        Guid g;
                        if (TryExtractGuid(animVal, out g) && g != Guid.Empty)
                            map[g] = controllerName;
                    }
                    object animsVal;
                    if (TryGetMember(asset, "Anims", out animsVal) && animsVal is IEnumerable)
                    {
                        foreach (object item in (IEnumerable)animsVal)
                        {
                            Guid g;
                            if (TryExtractGuid(item, out g) && g != Guid.Empty)
                                map[g] = controllerName;
                        }
                    }
                }
                else if (type == "ClipControllerData")
                {
                    object animVal;
                    if (TryGetMember(asset, "Anim", out animVal))
                    {
                        Guid g;
                        if (TryExtractGuid(animVal, out g) && g != Guid.Empty)
                            map[g] = controllerName;
                    }
                }
            }
            return map;
        }

        public static object ListAssets(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;

            string query = (p.Value<string>("query") ?? "").Trim();
            string typeFilter = (p.Value<string>("type") ?? "").Trim();
            int offset = Math.Max(0, p.Value<int?>("offset") ?? 0);
            int limit = ClampLimit(p.Value<int?>("limit") ?? DefaultLimit);

            try
            {
                Dictionary<Guid, string> controllers = BuildControllerMap();
                IDictionary dataNames = GetDataNames(ctx.Bank);
                var allTypes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var matched = new List<Dictionary<string, object>>();

                foreach (KeyValuePair<object, object> kv in EnumerateDictionary(dataNames))
                {
                    string key = kv.Key as string ?? kv.Key?.ToString() ?? "";
                    Guid id = kv.Value is Guid ? (Guid)kv.Value : Guid.Empty;
                    object asset;
                    if (!TryGetRef(id, out asset))
                        asset = null;

                    string assetType = asset != null ? GetAssetType(asset) : "Unknown";
                    allTypes[assetType] = allTypes.ContainsKey(assetType) ? allTypes[assetType] + 1 : 1;

                    string assetName = asset != null ? GetAssetName(asset) : "";
                    string controller;
                    controllers.TryGetValue(id, out controller);

                    if (!string.IsNullOrEmpty(query))
                    {
                        string haystack = key + " " + assetName + " " + id + " " + assetType + " " + (controller ?? "");
                        if (haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                    }
                    if (!string.IsNullOrEmpty(typeFilter) &&
                        assetType.IndexOf(typeFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    matched.Add(new Dictionary<string, object>
                    {
                        ["name"] = key,
                        ["asset_name"] = assetName,
                        ["id"] = id.ToString(),
                        ["type"] = assetType,
                        ["controller"] = controller,
                        ["display_name"] = controller != null ? controller + " (" + key + ")" : key
                    });
                }

                var page = new List<Dictionary<string, object>>();
                if (limit > 0)
                {
                    for (int i = offset; i < matched.Count && page.Count < limit; i++)
                        page.Add(matched[i]);
                }

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["total"] = matched.Count,
                    ["offset"] = offset,
                    ["limit"] = limit,
                    ["returned"] = page.Count,
                    ["types"] = allTypes,
                    ["assets"] = page
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "LIST_FAILED");
            }
        }

        private static bool TryResolveAsset(JObject p, BankContext ctx, bool requireInBank,
            out object asset, out Guid id, out string displayName, out Dictionary<string, object> error)
        {
            asset = null;
            id = Guid.Empty;
            displayName = "";
            error = null;

            string idText = p.Value<string>("id");
            if (string.IsNullOrEmpty(idText))
                idText = p.Value<string>("guid");
            string name = (p.Value<string>("name") ?? "").Trim();

            if (!string.IsNullOrEmpty(idText))
            {
                if (!Guid.TryParse(idText, out id))
                {
                    error = Err("id must be a GUID: " + idText, "INVALID_PARAMS");
                    return false;
                }
                if (!TryGetRef(id, out asset))
                {
                    error = Err("Ant asset not found for id " + id, "NOT_FOUND");
                    return false;
                }
                displayName = DataNameForId(ctx, id) ?? GetAssetName(asset);
                if (requireInBank && DataNameForId(ctx, id) == null)
                {
                    error = Err("Asset is not part of bank " + ctx.Id + "; load its bank or use its own context", "NOT_IN_BANK");
                    return false;
                }
                return true;
            }

            if (string.IsNullOrEmpty(name))
            {
                error = Err("id or name is required", "INVALID_PARAMS");
                return false;
            }

            string foundName = null;
            Guid dataGuid = Guid.Empty;
            foreach (KeyValuePair<object, object> kv in EnumerateDictionary(GetDataNames(ctx.Bank)))
            {
                string key = kv.Key as string ?? "";
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                {
                    foundName = key;
                    if (kv.Value is Guid)
                        dataGuid = (Guid)kv.Value;
                    break;
                }
            }
            if (dataGuid != Guid.Empty)
            {
                id = dataGuid;
                if (TryGetRef(id, out asset))
                {
                    displayName = foundName;
                    return true;
                }
            }

            var matches = new List<KeyValuePair<Guid, object>>();
            foreach (KeyValuePair<Guid, object> kv in RefSnapshot())
            {
                if (string.Equals(GetAssetName(kv.Value), name, StringComparison.OrdinalIgnoreCase))
                    matches.Add(kv);
            }
            if (matches.Count == 1)
            {
                id = matches[0].Key;
                asset = matches[0].Value;
                displayName = DataNameForId(ctx, id) ?? GetAssetName(asset);
                if (requireInBank && DataNameForId(ctx, id) == null)
                {
                    error = Err("Asset is not part of bank " + ctx.Id, "NOT_IN_BANK");
                    return false;
                }
                return true;
            }
            if (matches.Count > 1)
            {
                var idsList = new List<string>();
                for (int i = 0; i < matches.Count && i < 10; i++)
                    idsList.Add(matches[i].Key.ToString());
                string ids = string.Join(", ", idsList);
                error = Err("Ambiguous asset name '" + name + "'; pass id instead. Matches: " + ids, "AMBIGUOUS_ASSET");
                return false;
            }

            error = Err("Ant asset not found: " + name, "NOT_FOUND");
            return false;
        }

        private static List<Dictionary<string, object>> ReadReflectedFields(object asset, int maxItems)
        {
            var fields = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Name", "ID", "Bank", "RawData", "AssetType"
            };

            for (Type t = asset.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (PropertyInfo pi in t.GetProperties(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (pi.GetIndexParameters().Length != 0 || skip.Contains(pi.Name) || !seen.Add(pi.Name))
                        continue;
                    object val = null;
                    try { val = pi.GetValue(asset, null); } catch { continue; }
                    fields.Add(new Dictionary<string, object>
                    {
                        ["name"] = pi.Name,
                        ["type"] = TypeLabel(val),
                        ["value"] = ToJsonValue(val, maxItems, 0)
                    });
                }
                foreach (FieldInfo fi in t.GetFields(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (fi.Name.Contains("<") || skip.Contains(fi.Name) || !seen.Add(fi.Name))
                        continue;
                    object val = null;
                    try { val = fi.GetValue(asset); } catch { continue; }
                    fields.Add(new Dictionary<string, object>
                    {
                        ["name"] = fi.Name,
                        ["type"] = TypeLabel(val),
                        ["value"] = ToJsonValue(val, maxItems, 0)
                    });
                }
            }
            return fields;
        }

        private static List<Dictionary<string, object>> ReadAssetFields(object asset, int maxItems)
        {
            Dictionary<string, object> raw = GetRawData(asset);
            if (raw == null)
                return ReadReflectedFields(asset, maxItems);

            var fields = new List<Dictionary<string, object>>();
            foreach (KeyValuePair<string, object> kv in raw)
            {
                if (kv.Key.StartsWith("__", StringComparison.Ordinal))
                    continue;
                fields.Add(new Dictionary<string, object>
                {
                    ["name"] = kv.Key,
                    ["type"] = TypeLabel(kv.Value),
                    ["value"] = ToJsonValue(kv.Value, maxItems, 0)
                });
            }
            return fields;
        }

        public static object GetAsset(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;

            object asset;
            Guid id;
            string displayName;
            if (!TryResolveAsset(p, ctx, false, out asset, out id, out displayName, out error))
                return error;

            int maxItems = p.Value<int?>("max_items") ?? 100;
            if (maxItems < 0)
                maxItems = 0;

            try
            {
                Dictionary<string, object> raw = GetRawData(asset);
                var meta = new Dictionary<string, object>();
                if (raw != null)
                {
                    object v;
                    if (raw.TryGetValue("__name", out v)) meta["raw_name"] = ToJsonValue(v, maxItems, 0);
                    if (raw.TryGetValue("__guid", out v)) meta["raw_guid"] = ToJsonValue(v, maxItems, 0);
                    if (raw.TryGetValue("__key", out v)) meta["raw_key"] = ToJsonValue(v, maxItems, 0);
                    if (raw.TryGetValue("__typeHash", out v)) meta["type_hash"] = ToJsonValue(v, maxItems, 0);
                }

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["id"] = id.ToString(),
                    ["name"] = displayName,
                    ["asset_name"] = GetAssetName(asset),
                    ["type"] = GetAssetType(asset),
                    ["meta"] = meta,
                    ["fields"] = ReadAssetFields(asset, maxItems),
                    ["dirty"] = ctx.DirtyIds.Contains(id)
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "GET_FAILED");
            }
        }

        private static List<PathSegment> ParsePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("path is required");

            var segs = new List<PathSegment>();
            int i = 0;
            while (i < path.Length)
            {
                char c = path[i];
                if (c == '.')
                {
                    i++;
                    if (i >= path.Length)
                        throw new ArgumentException("path ends with '.'");
                    continue;
                }
                if (c == '[')
                {
                    int close = path.IndexOf(']', i + 1);
                    if (close < 0)
                        throw new ArgumentException("unclosed '[' in path");
                    string idxText = path.Substring(i + 1, close - i - 1).Trim();
                    if (!int.TryParse(idxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) || idx < 0)
                        throw new ArgumentException("invalid array index in path: " + idxText);
                    segs.Add(new PathSegment { IsIndex = true, Index = idx });
                    i = close + 1;
                }
                else
                {
                    int start = i;
                    while (i < path.Length && path[i] != '.' && path[i] != '[')
                        i++;
                    string key = path.Substring(start, i - start);
                    if (key.Length == 0)
                        throw new ArgumentException("empty segment in path");
                    segs.Add(new PathSegment { Key = key });
                }
            }
            if (segs.Count == 0)
                throw new ArgumentException("path is empty");
            return segs;
        }

        private static bool TryStepGet(object container, PathSegment seg, out object value, out string error)
        {
            value = null;
            error = null;
            if (container == null)
            {
                error = "path traverses a null value";
                return false;
            }

            IDictionary dict = container as IDictionary;
            if (dict != null)
            {
                if (seg.IsIndex)
                {
                    error = "array index used on a dictionary";
                    return false;
                }
                if (!TryDictionaryLookup(dict, seg.Key, out value))
                {
                    error = "property not found: " + seg.Key;
                    return false;
                }
                return true;
            }

            IList list = container as IList;
            if (list != null)
            {
                if (!seg.IsIndex)
                {
                    error = "property access on an array/list requires [index]: " + seg.Key;
                    return false;
                }
                if (seg.Index < 0 || seg.Index >= list.Count)
                {
                    error = "index out of range: " + seg.Index + " (count " + list.Count + ")";
                    return false;
                }
                value = list[seg.Index];
                return true;
            }

            if (seg.IsIndex)
            {
                error = "array index used on an object";
                return false;
            }
            if (!TryGetMember(container, seg.Key, out value))
            {
                error = "member not found: " + seg.Key;
                return false;
            }
            return true;
        }

        private static bool TryStepSet(object container, PathSegment seg, object value, bool createMissing, out string error)
        {
            error = null;
            if (container == null)
            {
                error = "path traverses a null value";
                return false;
            }

            IDictionary dict = container as IDictionary;
            if (dict != null)
            {
                if (seg.IsIndex)
                {
                    error = "array index used on a dictionary";
                    return false;
                }
                if (!createMissing && !dict.Contains(seg.Key))
                {
                    error = "property not found: " + seg.Key;
                    return false;
                }
                dict[seg.Key] = value;
                return true;
            }

            IList list = container as IList;
            if (list != null)
            {
                if (!seg.IsIndex)
                {
                    error = "array/list access requires [index]";
                    return false;
                }
                if (seg.Index < 0 || seg.Index >= list.Count)
                {
                    error = "index out of range: " + seg.Index + " (count " + list.Count + ")";
                    return false;
                }
                try
                {
                    list[seg.Index] = value;
                }
                catch (Exception ex)
                {
                    error = "array element type mismatch: " + Unwrap(ex).Message;
                    return false;
                }
                return true;
            }
            error = "cannot write to member " + seg.Key + " on " + container.GetType().Name;
            return false;
        }

        private static void ApplyAssetDataSet(object asset, Dictionary<string, object> raw)
        {
            Type antAssetType = FindType("AssetBankPlugin.Ant.AntAsset");
            if (antAssetType == null)
                throw new InvalidOperationException("AntAsset type missing");
            MethodInfo setData = antAssetType.GetMethod("SetData", new[] { typeof(Dictionary<string, object>) });
            if (setData == null)
                throw new InvalidOperationException("AntAsset.SetData not found");
            try
            {
                setData.Invoke(asset, new object[] { raw });
            }
            catch (TargetInvocationException ex)
            {
                throw Unwrap(ex);
            }
        }

        public static object GetProperty(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;

            object asset;
            Guid id;
            string displayName;
            if (!TryResolveAsset(p, ctx, false, out asset, out id, out displayName, out error))
                return error;

            string path = p.Value<string>("path") ?? "";
            int maxItems = p.Value<int?>("max_items") ?? 100;
            if (maxItems < 0)
                maxItems = 0;

            try
            {
                List<PathSegment> segs = ParsePath(path);
                Dictionary<string, object> raw = GetRawData(asset);
                object container = raw != null ? (object)raw : asset;
                object value = null;
                string stepError;
                foreach (PathSegment seg in segs)
                {
                    if (!TryStepGet(container, seg, out value, out stepError))
                        return Err(stepError + " (path: " + path + ")", "PATH_NOT_FOUND");
                    container = value;
                }

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["id"] = id.ToString(),
                    ["name"] = displayName,
                    ["path"] = path,
                    ["type"] = TypeLabel(value),
                    ["value"] = ToJsonValue(value, maxItems, 0)
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "GET_FAILED");
            }
        }

        // ---- typed JSON value conversion ----

        private static object ConvertUntyped(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
                return null;
            switch (token.Type)
            {
                case JTokenType.String: return token.Value<string>();
                case JTokenType.Boolean: return token.Value<bool>();
                case JTokenType.Float: return token.Value<double>();
                case JTokenType.Integer:
                    {
                        long l;
                        if (long.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                            return l;
                        ulong u;
                        if (ulong.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out u))
                            return u;
                        return token.Value<double>();
                    }
                case JTokenType.Object:
                    {
                        var d = new Dictionary<string, object>();
                        foreach (JProperty prop in ((JObject)token).Properties())
                            d[prop.Name] = ConvertUntyped(prop.Value);
                        return d;
                    }
                case JTokenType.Array:
                    {
                        JArray arr = (JArray)token;
                        var values = new object[arr.Count];
                        for (int i = 0; i < arr.Count; i++)
                            values[i] = ConvertUntyped(arr[i]);
                        return values;
                    }
                default:
                    return token.ToString();
            }
        }

        private static object ConvertNumeric(JToken token, Type targetType)
        {
            if (token == null || token.Type == JTokenType.Null)
                throw new ArgumentException("null is not valid for " + targetType.Name);

            decimal dec;
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                dec = token.Value<decimal>();
            }
            else if (token.Type == JTokenType.String)
            {
                if (!decimal.TryParse(token.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out dec))
                    throw new ArgumentException("not a number: " + token);
            }
            else
            {
                throw new ArgumentException("not a number: " + token);
            }

            if (targetType == typeof(float))
                return (float)dec;
            if (targetType == typeof(double))
                return (double)dec;
            if (targetType == typeof(decimal))
                return dec;
            if (targetType == typeof(sbyte)) return checked((sbyte)decimal.Truncate(dec));
            if (targetType == typeof(byte)) return checked((byte)decimal.Truncate(dec));
            if (targetType == typeof(short)) return checked((short)decimal.Truncate(dec));
            if (targetType == typeof(ushort)) return checked((ushort)decimal.Truncate(dec));
            if (targetType == typeof(int)) return checked((int)decimal.Truncate(dec));
            if (targetType == typeof(uint)) return checked((uint)decimal.Truncate(dec));
            if (targetType == typeof(long)) return checked((long)decimal.Truncate(dec));
            if (targetType == typeof(ulong)) return checked((ulong)decimal.Truncate(dec));
            throw new ArgumentException("unsupported numeric type " + targetType.Name);
        }

        private static object ConvertToken(JToken token, Type targetType, object existingValue, bool createMissing)
        {
            if (targetType == null)
                targetType = existingValue != null ? existingValue.GetType() : typeof(object);

            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
            {
                if (targetType == typeof(object) || !targetType.IsValueType ||
                    Nullable.GetUnderlyingType(targetType) != null)
                    return null;
                throw new ArgumentException("null is not valid for " + targetType.Name);
            }

            if (targetType == typeof(object))
            {
                if (existingValue != null)
                    return ConvertToken(token, existingValue.GetType(), existingValue, createMissing);
                return ConvertUntyped(token);
            }

            if (targetType == typeof(string))
            {
                if (token.Type == JTokenType.String)
                {
                    string sv = token.Value<string>();
                    string oldStr = existingValue as string;
                    if (oldStr != null && oldStr.Length == 16 &&
                        ulong.TryParse(oldStr, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
                    {
                        Guid g;
                        if (Guid.TryParse(sv, out g))
                            return GuidToKey(g).ToString("X16");
                    }
                    return sv;
                }
                return token.ToString(Formatting.None);
            }

            if (targetType == typeof(Guid))
            {
                if (token.Type != JTokenType.String)
                    throw new ArgumentException("Guid value must be a string");
                string s = token.Value<string>().Trim();
                Guid g;
                if (Guid.TryParse(s, out g))
                    return g;
                if (s.Length == 16 && ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong key))
                    return KeyToGuid(key);
                throw new ArgumentException("invalid Guid: " + s);
            }

            if (targetType == typeof(bool))
            {
                if (token.Type == JTokenType.Boolean)
                    return token.Value<bool>();
                if (token.Type == JTokenType.Integer)
                    return token.Value<int>() != 0;
                if (token.Type == JTokenType.String && bool.TryParse(token.Value<string>(), out bool b))
                    return b;
                throw new ArgumentException("not a boolean: " + token);
            }

            if (targetType.IsEnum)
            {
                if (token.Type == JTokenType.Integer)
                    return Enum.ToObject(targetType, token.Value<long>());
                if (token.Type == JTokenType.String)
                    return Enum.Parse(targetType, token.Value<string>(), true);
                throw new ArgumentException("not an enum value: " + token);
            }

            if (targetType.IsPrimitive && targetType != typeof(char))
                return ConvertNumeric(token, targetType);

            if (targetType.IsArray)
            {
                JArray arr = token as JArray;
                if (arr == null)
                    throw new ArgumentException("array value required for " + TypeLabel(targetType));
                Type elemType = targetType.GetElementType();
                Array oldArr = existingValue as Array;
                if (oldArr != null && arr.Count != oldArr.Length)
                    throw new ArgumentException("array length mismatch: expected " + oldArr.Length + ", got " + arr.Count);
                Array newArr = Array.CreateInstance(elemType, arr.Count);
                for (int i = 0; i < arr.Count; i++)
                {
                    object oldElem = oldArr != null ? oldArr.GetValue(i) : null;
                    newArr.SetValue(ConvertToken(arr[i], elemType, oldElem, createMissing), i);
                }
                return newArr;
            }

            if (typeof(IDictionary).IsAssignableFrom(targetType))
            {
                JObject jo = token as JObject;
                if (jo == null)
                    throw new ArgumentException("object value required for " + targetType.Name);
                Dictionary<string, object> oldDict = existingValue as Dictionary<string, object>;
                var result = new Dictionary<string, object>();
                if (oldDict != null)
                {
                    foreach (KeyValuePair<string, object> kv in oldDict)
                        result[kv.Key] = kv.Value;
                }
                foreach (JProperty prop in jo.Properties())
                {
                    object oldChild = null;
                    bool hasOld = oldDict != null && oldDict.TryGetValue(prop.Name, out oldChild);
                    if (!hasOld && !createMissing)
                        throw new ArgumentException("struct field not found: " + prop.Name);
                    result[prop.Name] = ConvertToken(prop.Value,
                        hasOld && oldChild != null ? oldChild.GetType() : typeof(object),
                        oldChild, createMissing);
                }
                return result;
            }

            if (typeof(IList).IsAssignableFrom(targetType))
            {
                JArray arr = token as JArray;
                if (arr == null)
                    throw new ArgumentException("array value required for " + targetType.Name);
                var list = new List<object>(arr.Count);
                IList oldList = existingValue as IList;
                for (int i = 0; i < arr.Count; i++)
                {
                    object oldElem = oldList != null && i < oldList.Count ? oldList[i] : null;
                    list.Add(ConvertToken(arr[i], oldElem != null ? oldElem.GetType() : typeof(object), oldElem, createMissing));
                }
                return list;
            }

            throw new ArgumentException("unsupported value type: " + targetType.FullName);
        }

        public static object SetProperty(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;
            if (ctx.Variant != "bfn")
                return Err("Property writing requires the BfN AssetBankPlugin variant", "NOT_SUPPORTED");

            object asset;
            Guid id;
            string displayName;
            if (!TryResolveAsset(p, ctx, true, out asset, out id, out displayName, out error))
                return error;

            Dictionary<string, object> raw = GetRawData(asset);
            if (raw == null)
                return Err("Asset has no RawData; property writing is not supported for this asset", "NOT_SUPPORTED");

            string path = p.Value<string>("path") ?? "";
            JToken newToken = p["value"];
            if (newToken == null)
                return Err("value is required", "INVALID_PARAMS");
            bool createMissing = p.Value<bool?>("create_missing") ?? false;

            object oldValue = null;
            bool haveOld = false;
            try
            {
                List<PathSegment> segs = ParsePath(path);
                object container = raw;
                string stepError;
                for (int i = 0; i < segs.Count - 1; i++)
                {
                    object child;
                    if (!TryStepGet(container, segs[i], out child, out stepError))
                        return Err(stepError + " (path: " + path + ")", "PATH_NOT_FOUND");
                    container = child;
                }
                PathSegment last = segs[segs.Count - 1];
                object parent = container;
                haveOld = TryStepGet(parent, last, out oldValue, out stepError);
                if (!haveOld && !createMissing)
                    return Err(stepError + " (path: " + path + ")", "PATH_NOT_FOUND");

                Type targetType = haveOld && oldValue != null ? oldValue.GetType() : typeof(object);
                object converted;
                try
                {
                    converted = ConvertToken(newToken, targetType, oldValue, createMissing);
                }
                catch (Exception ex)
                {
                    return Err("Cannot convert value for " + path + ": " + Unwrap(ex).Message, "INVALID_VALUE");
                }

                string setError;
                if (!TryStepSet(parent, last, converted, createMissing, out setError))
                    return Err(setError, "SET_FAILED");

                try
                {
                    ApplyAssetDataSet(asset, raw);
                }
                catch (Exception ex)
                {
                    if (haveOld)
                    {
                        try { TryStepSet(parent, last, oldValue, true, out setError); } catch { }
                        try { ApplyAssetDataSet(asset, raw); } catch { }
                    }
                    return Err("Asset rejected the new value: " + Unwrap(ex).Message, "SET_FAILED");
                }

                if (!ctx.DirtyIds.Contains(id))
                {
                    ctx.DirtyIds.Add(id);
                    ctx.DirtyOrder.Add(id);
                }

                int maxItems = p.Value<int?>("max_items") ?? 20;
                if (maxItems < 0)
                    maxItems = 0;

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["id"] = id.ToString(),
                    ["name"] = displayName,
                    ["path"] = path,
                    ["old_value"] = haveOld ? ToJsonValue(oldValue, maxItems, 0) : null,
                    ["new_value"] = ToJsonValue(converted, maxItems, 0),
                    ["type"] = TypeLabel(converted),
                    ["dirty_asset_count"] = ctx.DirtyIds.Count
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "SET_FAILED");
            }
        }

        // ---- BfN binary DAT2 writer helpers ----

        private static uint ReadU32(byte[] b, int o, bool big)
        {
            return big
                ? (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3])
                : (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        }

        private static ulong ReadU64(byte[] b, int o, bool big)
        {
            if (big)
            {
                return ((ulong)b[o] << 56) | ((ulong)b[o + 1] << 48) | ((ulong)b[o + 2] << 40) |
                       ((ulong)b[o + 3] << 32) | ((ulong)b[o + 4] << 24) | ((ulong)b[o + 5] << 16) |
                       ((ulong)b[o + 6] << 8) | b[o + 7];
            }
            return (ulong)b[o] | ((ulong)b[o + 1] << 8) | ((ulong)b[o + 2] << 16) |
                   ((ulong)b[o + 3] << 24) | ((ulong)b[o + 4] << 32) | ((ulong)b[o + 5] << 40) |
                   ((ulong)b[o + 6] << 48) | ((ulong)b[o + 7] << 56);
        }

        private static void WriteU64(byte[] b, int o, ulong value, bool big)
        {
            for (int i = 0; i < 8; i++)
            {
                byte v = big ? (byte)(value >> (56 - i * 8)) : (byte)(value >> (i * 8));
                b[o + i] = v;
            }
        }

        private static long Decode60Bit(ulong raw)
        {
            return (long)raw << 4 >> 4;
        }

        private static bool DetectBigEndian(byte[] bank)
        {
            if (bank == null)
                return false;
            for (int i = 0; i + 8 <= bank.Length; i++)
            {
                if (bank[i] == 'G' && bank[i + 1] == 'D' && bank[i + 2] == '.')
                    return bank[i + 7] == 'b';
            }
            return false;
        }

        private static int FindDat2SectionStart(byte[] bank, uint typeHash, ulong assetKey, int keyFieldOffset, bool big)
        {
            int keyAbsOff = 44 + keyFieldOffset;
            int pos = 0;
            while (pos + 12 <= bank.Length)
            {
                if (bank[pos] == 'G' && bank[pos + 1] == 'D' && bank[pos + 2] == '.' &&
                    bank[pos + 3] == 'D' && bank[pos + 4] == 'A' && bank[pos + 5] == 'T' && bank[pos + 6] == '2')
                {
                    uint sz = ReadU32(bank, pos + 8, big);
                    if (pos + 32 <= bank.Length)
                    {
                        uint secHash = ReadU32(bank, pos + 28, big);
                        if (secHash == typeHash && pos + keyAbsOff + 8 <= bank.Length &&
                            ReadU64(bank, pos + keyAbsOff, big) == assetKey)
                            return pos;
                    }
                    pos += (int)Math.Max(sz, 1u);
                }
                else
                {
                    pos++;
                }
            }
            return -1;
        }

        private static byte[] SpliceSection(byte[] bank, int sectionStart, byte[] newSection, bool big)
        {
            int oldSize = (int)ReadU32(bank, sectionStart + 8, big);
            byte[] result = new byte[bank.Length - oldSize + newSection.Length];
            Buffer.BlockCopy(bank, 0, result, 0, sectionStart);
            Buffer.BlockCopy(newSection, 0, result, sectionStart, newSection.Length);
            Buffer.BlockCopy(bank, sectionStart + oldSize, result, sectionStart + newSection.Length,
                bank.Length - sectionStart - oldSize);
            return result;
        }

        private static byte[] AppendSection(byte[] bank, byte[] section)
        {
            byte[] result = new byte[bank.Length + section.Length];
            Buffer.BlockCopy(bank, 0, result, 0, bank.Length);
            Buffer.BlockCopy(section, 0, result, bank.Length, section.Length);
            return result;
        }

        private static object GetClasses2(BankContext ctx)
        {
            object classes = GetMember(ctx.Bank, "Classes2");
            if (classes == null)
                throw new InvalidOperationException("Bank has no Classes2 (not a BfN DAT2 bank)");
            return classes;
        }

        private static int FindKeyFieldOffset(object classes2, uint typeHash)
        {
            object layout;
            if (TryDictionaryLookup(classes2, typeHash, out layout) && layout != null)
            {
                object elements = GetMember(layout, "Elements");
                IEnumerable en = elements as IEnumerable;
                if (en != null)
                {
                    foreach (object field in en)
                    {
                        string name = GetMember(field, "Name") as string;
                        if (name == "__key" || name == "__guid")
                        {
                            object off = GetMember(field, "Offset");
                            if (off != null)
                                return Convert.ToInt32(off, CultureInfo.InvariantCulture);
                        }
                    }
                }
            }
            return 16;
        }

        private static byte[] SerializeAssetSection(BankContext ctx, object asset)
        {
            Type serializer = FindType("AssetBankPlugin.Import.DynamicDat2Serializer");
            if (serializer == null)
                throw new InvalidOperationException("DynamicDat2Serializer is not loaded");
            object classes2 = GetClasses2(ctx);
            return (byte[])InvokeStatic(serializer, "Serialize",
                new object[] { asset, classes2, ctx.BigEndian });
        }

        private static uint GetAssetTypeHash(BankContext ctx, object asset)
        {
            Type serializer = FindType("AssetBankPlugin.Import.DynamicDat2Serializer");
            if (serializer == null)
                throw new InvalidOperationException("DynamicDat2Serializer is not loaded");
            object classes2 = GetClasses2(ctx);
            return (uint)InvokeStatic(serializer, "GetTypeHashForAsset",
                new object[] { asset, classes2 });
        }

        private static void WriteU32(byte[] b, int o, uint value, bool big)
        {
            for (int i = 0; i < 4; i++)
            {
                byte v = big ? (byte)(value >> (24 - i * 8)) : (byte)(value >> (i * 8));
                b[o + i] = v;
            }
        }

        private static byte[] PatchHeaderCompat(byte[] bank, ulong[] newKeys, bool fallbackBigEndian)
        {
            if (bank == null || bank.Length < 128)
                throw new ArgumentException("Bank bytes are too small to contain a valid header.");

            int metaOffset = -1;
            bool headerBig = false;
            for (int i = 0; i <= 64; i += 4)
            {
                uint ptBE = ReadU32(bank, i + 4, true);
                if (ptBE <= 16)
                {
                    uint mb = ReadU32(bank, i, true);
                    uint ac = ReadU32(bank, i + 8, true);
                    uint ab = ReadU32(bank, i + 32, true);
                    if (mb > 0 && mb < bank.Length && ac < 500000 && ab > 0 && ab <= bank.Length)
                    {
                        metaOffset = i;
                        headerBig = true;
                        break;
                    }
                }

                uint ptLE = ReadU32(bank, i + 4, false);
                if (ptLE <= 16)
                {
                    uint mb = ReadU32(bank, i, false);
                    uint ac = ReadU32(bank, i + 8, false);
                    uint ab = ReadU32(bank, i + 32, false);
                    if (mb > 0 && mb < bank.Length && ac < 500000 && ab > 0 && ab <= bank.Length)
                    {
                        metaOffset = i;
                        headerBig = false;
                        break;
                    }
                }
            }
            if (metaOffset == -1)
                throw new Exception("Could not locate valid PackageMeta header.");

            uint originalMetaBytes = ReadU32(bank, metaOffset, headerBig);
            uint packageType = ReadU32(bank, metaOffset + 4, headerBig);
            uint assetCount = ReadU32(bank, metaOffset + 8, headerBig);
            uint exportCount = ReadU32(bank, metaOffset + 12, headerBig);
            uint importCount = ReadU32(bank, metaOffset + 16, headerBig);
            uint importEntryCount = ReadU32(bank, metaOffset + 20, headerBig);
            uint keyMapCount = ReadU32(bank, metaOffset + 24, headerBig);
            uint maxInternalResolveCount = ReadU32(bank, metaOffset + 28, headerBig);
            long pos = metaOffset + 36;

            bool tocBig = headerBig;
            if (assetCount >= 2)
            {
                long k1Le = (long)ReadU64(bank, (int)pos, false);
                long k2Le = (long)ReadU64(bank, (int)pos + 16, false);
                long k1Be = (long)ReadU64(bank, (int)pos, true);
                long k2Be = (long)ReadU64(bank, (int)pos + 16, true);
                if (k1Le <= k2Le && k1Be > k2Be)
                    tocBig = false;
                else if (k1Be <= k2Be && k1Le > k2Le)
                    tocBig = true;
            }

            var assetKeys = new List<KeyValuePair<long, ulong>>((int)assetCount + newKeys.Length);
            for (int i = 0; i < assetCount; i++)
            {
                long key = (long)ReadU64(bank, (int)pos, tocBig);
                ulong ptr = ReadU64(bank, (int)pos + 8, tocBig);
                assetKeys.Add(new KeyValuePair<long, ulong>(key, ptr));
                pos += 16;
            }

            var exportKeys = new List<long>((int)exportCount + newKeys.Length);
            for (int i = 0; i < exportCount; i++)
            {
                exportKeys.Add((long)ReadU64(bank, (int)pos, tocBig));
                pos += 8;
            }

            int importAssetsSize = (int)importCount * 16;
            byte[] importAssetsData = new byte[importAssetsSize];
            Buffer.BlockCopy(bank, (int)pos, importAssetsData, 0, importAssetsSize);
            pos += importAssetsSize;

            int importEntriesSize = (int)importEntryCount * 16;
            byte[] importEntriesData = new byte[importEntriesSize];
            Buffer.BlockCopy(bank, (int)pos, importEntriesData, 0, importEntriesSize);
            pos += importEntriesSize;

            int keyMapSize = (int)keyMapCount * 16;
            byte[] assetKeyMapData = new byte[keyMapSize];
            Buffer.BlockCopy(bank, (int)pos, assetKeyMapData, 0, keyMapSize);
            pos += keyMapSize;

            int dataBlobStart = (int)pos;
            int dataBlobSize = bank.Length - dataBlobStart;
            byte[] dataBlob = new byte[dataBlobSize];
            Buffer.BlockCopy(bank, dataBlobStart, dataBlob, 0, dataBlobSize);

            if (dataBlob.Length >= 12 &&
                dataBlob[0] == 'G' && dataBlob[1] == 'D' && dataBlob[2] == '.' &&
                dataBlob[3] == 'S' && dataBlob[4] == 'T' && dataBlob[5] == 'R' && dataBlob[6] == 'M')
            {
                bool strmBig = dataBlob[7] == 'b';
                WriteU32(dataBlob, 8, (uint)dataBlobSize, strmBig);
            }

            foreach (ulong newKey in newKeys)
            {
                assetKeys.Add(new KeyValuePair<long, ulong>((long)newKey, 0));
                exportKeys.Add((long)newKey);
            }
            assetKeys.Sort(CompareKeyAssetPairs);
            exportKeys.Sort();

            uint newAssetCount = (uint)assetKeys.Count;
            long newAssetKeysSize = (long)newAssetCount * 16;
            uint newExportCount = (uint)exportKeys.Count;
            long newExportSize = (long)newExportCount * 8;

            long originalCalculatedSum = 36 + ((long)assetCount * 16) + ((long)exportCount * 8) +
                                         importAssetsSize + importEntriesSize + keyMapSize;
            long metaBytesDelta = originalMetaBytes - originalCalculatedSum;
            long newCalculatedSum = 36 + newAssetKeysSize + newExportSize + importAssetsSize + importEntriesSize + keyMapSize;
            uint newMetaBytes = (uint)(newCalculatedSum + metaBytesDelta);
            uint newAssetBytes = (uint)dataBlobSize;

            long newTotalSize = metaOffset + newMetaBytes + newAssetBytes;
            byte[] newBank = new byte[newTotalSize];
            Buffer.BlockCopy(bank, 0, newBank, 0, metaOffset);

            WriteU32(newBank, metaOffset, newMetaBytes, headerBig);
            WriteU32(newBank, metaOffset + 4, packageType, headerBig);
            WriteU32(newBank, metaOffset + 8, newAssetCount, headerBig);
            WriteU32(newBank, metaOffset + 12, newExportCount, headerBig);
            WriteU32(newBank, metaOffset + 16, importCount, headerBig);
            WriteU32(newBank, metaOffset + 20, importEntryCount, headerBig);
            WriteU32(newBank, metaOffset + 24, keyMapCount, headerBig);
            WriteU32(newBank, metaOffset + 28, maxInternalResolveCount, headerBig);
            WriteU32(newBank, metaOffset + 32, newAssetBytes, headerBig);

            int writePos = metaOffset + 36;
            foreach (KeyValuePair<long, ulong> pair in assetKeys)
            {
                WriteU64(newBank, writePos, (ulong)pair.Key, tocBig);
                WriteU64(newBank, writePos + 8, pair.Value, tocBig);
                writePos += 16;
            }
            foreach (long eKey in exportKeys)
            {
                WriteU64(newBank, writePos, (ulong)eKey, tocBig);
                writePos += 8;
            }
            Buffer.BlockCopy(importAssetsData, 0, newBank, writePos, importAssetsData.Length);
            writePos += importAssetsData.Length;
            Buffer.BlockCopy(importEntriesData, 0, newBank, writePos, importEntriesData.Length);
            writePos += importEntriesData.Length;
            Buffer.BlockCopy(assetKeyMapData, 0, newBank, writePos, assetKeyMapData.Length);
            writePos += assetKeyMapData.Length;
            Buffer.BlockCopy(dataBlob, 0, newBank, writePos, dataBlob.Length);
            return newBank;
        }

        private static int CompareKeyAssetPairs(KeyValuePair<long, ulong> x, KeyValuePair<long, ulong> y)
        {
            return x.Key.CompareTo(y.Key);
        }

        private static byte[] PatchHeaderForKeys(byte[] bank, ulong[] keys, bool big)
        {
            Type patcher = FindType("AssetBankPlugin.Import.BankHeaderPatcher");
            if (patcher != null)
            {
                try
                {
                    return (byte[])InvokeStatic(patcher, "PatchHeaderForKeys",
                        new object[] { bank, keys, big });
                }
                catch
                {
                    // The plugin rejects BfN package type 5; use the relaxed copy below.
                }
            }
            return PatchHeaderCompat(bank, keys, big);
        }

        private static void WriteContextBytes(BankContext ctx, byte[] bytes)
        {
            if (!string.IsNullOrEmpty(ctx.ResName))
            {
                App.AssetManager.ModifyRes(ctx.ResName, bytes);
                return;
            }
            if (ctx.ChunkId.HasValue)
            {
                bool ok = App.AssetManager.ModifyChunk(ctx.ChunkId.Value, bytes);
                if (!ok)
                    throw new InvalidOperationException("ModifyChunk returned false for " + ctx.ChunkId.Value);
                return;
            }
            throw new InvalidOperationException("Bank context has no RES or chunk target to write");
        }

        public static object Save(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;
            if (ctx.Variant != "bfn")
                return Err("Saving bank bytes requires the BfN AssetBankPlugin variant", "NOT_SUPPORTED");

            if (ctx.DirtyIds.Count == 0 && !ctx.BytesDirty)
            {
                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["changed"] = false,
                    ["saved_assets"] = new List<object>(),
                    ["message"] = "No unsaved changes"
                };
            }

            try
            {
                byte[] working = ctx.Bytes;
                var saved = new List<Dictionary<string, object>>();
                object classes2 = GetClasses2(ctx);

                foreach (Guid id in ctx.DirtyOrder)
                {
                    if (!ctx.DirtyIds.Contains(id))
                        continue;
                    object asset;
                    if (!TryGetRef(id, out asset) || asset == null)
                        return Err("Dirty asset not found in AntRefTable: " + id, "SAVE_FAILED");

                    Dictionary<string, object> raw = GetRawData(asset);
                    if (raw == null)
                        return Err("Asset has no RawData: " + id, "SAVE_FAILED");
                    ApplyAssetDataSet(asset, raw);

                    byte[] newSection = SerializeAssetSection(ctx, asset);
                    uint typeHash = GetAssetTypeHash(ctx, asset);
                    ulong key = GuidToKey(id);
                    int keyOffset = FindKeyFieldOffset(classes2, typeHash);
                    int secStart = FindDat2SectionStart(working, typeHash, key, keyOffset, ctx.BigEndian);
                    if (secStart < 0)
                        return Err("Cannot locate binary section for asset " + (DataNameForId(ctx, id) ?? id.ToString()), "SECTION_NOT_FOUND");

                    working = SpliceSection(working, secStart, newSection, ctx.BigEndian);
                    saved.Add(new Dictionary<string, object>
                    {
                        ["id"] = id.ToString(),
                        ["name"] = DataNameForId(ctx, id) ?? GetAssetName(asset),
                        ["section_bytes"] = newSection.Length
                    });
                }

                object newBank;
                string variant;
                ParseBank(working, ctx.BundleId, out newBank, out variant);

                int sizeBefore = ctx.Bytes.Length;
                WriteContextBytes(ctx, working);

                ctx.Bytes = working;
                ctx.Bank = newBank;
                ctx.Variant = variant;
                ctx.DirtyIds.Clear();
                ctx.DirtyOrder.Clear();
                ctx.BytesDirty = false;

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["changed"] = true,
                    ["written"] = true,
                    ["size_before"] = sizeBefore,
                    ["size_after"] = working.Length,
                    ["saved_assets"] = saved,
                    ["res_name"] = ctx.ResName,
                    ["res_rid"] = ctx.ResRid.HasValue ? ctx.ResRid.Value.ToString(CultureInfo.InvariantCulture) : null,
                    ["chunk_id"] = ctx.ChunkId.HasValue ? ctx.ChunkId.Value.ToString() : null
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "SAVE_FAILED");
            }
        }

        // ---- duplicate ----

        private static ulong GenerateRandom64BitKey()
        {
            using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider())
            {
                byte[] bytes = new byte[8];
                rng.GetBytes(bytes);
                return BitConverter.ToUInt64(bytes, 0);
            }
        }

        private static object DeepCopyRaw(object obj)
        {
            if (obj == null)
                return null;
            if (obj is Dictionary<string, object>)
            {
                var src = (Dictionary<string, object>)obj;
                var dst = new Dictionary<string, object>(src.Count);
                foreach (KeyValuePair<string, object> kv in src)
                    dst[kv.Key] = DeepCopyRaw(kv.Value);
                return dst;
            }
            if (obj is string || obj.GetType().IsPrimitive || obj is Guid || obj is decimal || obj.GetType().IsEnum)
                return obj;
            if (obj is Array)
            {
                Array src = (Array)obj;
                Type elem = src.GetType().GetElementType();
                if (elem != null && elem.IsValueType)
                    return src.Clone();
                Array dst = Array.CreateInstance(elem ?? typeof(object), src.Length);
                for (int i = 0; i < src.Length; i++)
                    dst.SetValue(DeepCopyRaw(src.GetValue(i)), i);
                return dst;
            }
            if (obj is IList)
            {
                IList src = (IList)obj;
                var dst = new List<object>(src.Count);
                foreach (object item in src)
                    dst.Add(DeepCopyRaw(item));
                return dst;
            }
            return obj;
        }

        private static string MakeCopyName(object bank, string original)
        {
            string candidate;
            if (original.IndexOf("_copy", StringComparison.Ordinal) < 0)
            {
                candidate = original + "_copy";
            }
            else
            {
                int copyIdx = original.LastIndexOf("_copy", StringComparison.Ordinal);
                string suffix = original.Substring(copyIdx + 5);
                if (int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                    candidate = original.Substring(0, copyIdx + 5) + (n + 1).ToString(CultureInfo.InvariantCulture);
                else
                    candidate = original + "2";
            }

            IDictionary names = GetDataNames(bank);
            string unique = candidate;
            int counter = 2;
            while (names != null && names.Contains(unique))
            {
                unique = candidate + "_" + counter.ToString(CultureInfo.InvariantCulture);
                counter++;
            }
            return unique;
        }

        public static object DuplicateAsset(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;
            if (ctx.Variant != "bfn")
                return Err("Duplicating assets requires the BfN AssetBankPlugin variant", "NOT_SUPPORTED");
            if (ctx.DirtyIds.Count > 0)
                return Err("Bank has unsaved property edits; call assetbank_save first", "PENDING_EDITS");

            object source;
            Guid sourceId;
            string sourceDisplay;
            if (!TryResolveAsset(p, ctx, true, out source, out sourceId, out sourceDisplay, out error))
                return error;

            try
            {
                Dictionary<string, object> sourceRaw = GetRawData(source);
                if (sourceRaw == null)
                    return Err("Asset has no RawData to duplicate", "NOT_SUPPORTED");

                var newRaw = (Dictionary<string, object>)DeepCopyRaw(sourceRaw);
                ulong newKey = GenerateRandom64BitKey();
                Guid newGuid = KeyToGuid(newKey);

                string requestedName = (p.Value<string>("new_name") ?? "").Trim();
                string newName;
                if (!string.IsNullOrEmpty(requestedName))
                {
                    if (GetDataNames(ctx.Bank).Contains(requestedName))
                        return Err("Asset name already exists in bank: " + requestedName, "ALREADY_EXISTS");
                    newName = requestedName;
                }
                else
                {
                    newName = MakeCopyName(ctx.Bank, sourceDisplay);
                }

                newRaw["__name"] = newName;
                newRaw["__guid"] = newGuid;
                newRaw["__key"] = newKey;

                object newAsset = Activator.CreateInstance(source.GetType());
                SetMember(newAsset, "AssetType", GetAssetType(source));
                SetMember(newAsset, "Bank", GetMember(source, "Bank"));
                SetMember(newAsset, "RawData", newRaw);
                ApplyAssetDataSet(newAsset, newRaw);

                byte[] newSection = SerializeAssetSection(ctx, newAsset);
                int sizeBefore = ctx.Bytes.Length;
                byte[] bytes = AppendSection(ctx.Bytes, newSection);
                bytes = PatchHeaderForKeys(bytes, new[] { newKey }, ctx.BigEndian);

                object newBank;
                string variant;
                ParseBank(bytes, ctx.BundleId, out newBank, out variant);

                ctx.Bytes = bytes;
                ctx.Bank = newBank;
                ctx.Variant = variant;
                ctx.BytesDirty = true;

                object verified;
                if (!TryGetRef(newGuid, out verified) || verified == null)
                    return Err("Duplicated asset was written to bytes but is not resolvable after parse", "DUPLICATE_FAILED");

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["source_id"] = sourceId.ToString(),
                    ["source_name"] = sourceDisplay,
                    ["id"] = newGuid.ToString(),
                    ["name"] = newName,
                    ["type"] = GetAssetType(newAsset),
                    ["key_hex"] = newKey.ToString("X16"),
                    ["size_before"] = sizeBefore,
                    ["size_after"] = bytes.Length,
                    ["written"] = false,
                    ["message"] = "Duplicate is in the bank buffer; call assetbank_save to write it"
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "DUPLICATE_FAILED");
            }
        }

        // ---- text dump ----

        private static void AppendRawDump(StringBuilder sb, Dictionary<string, object> data, int indent)
        {
            if (data == null)
                return;
            string space = new string(' ', indent * 4);
            foreach (KeyValuePair<string, object> kv in data)
            {
                if (string.Equals(kv.Key, "Data", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(kv.Key, "ConstantPalette", StringComparison.OrdinalIgnoreCase))
                {
                    Array arr = kv.Value as Array;
                    if (arr != null)
                        sb.AppendLine(space + kv.Key + " (Array, Count: " + arr.Length + ") [Content Omitted]");
                    else
                        sb.AppendLine(space + kv.Key + ": " + (kv.Value ?? "null") + " [Content Omitted]");
                    continue;
                }

                Dictionary<string, object> nested = kv.Value as Dictionary<string, object>;
                if (nested != null)
                {
                    sb.AppendLine(space + kv.Key + " (Block):");
                    AppendRawDump(sb, nested, indent + 1);
                    continue;
                }

                object[] arrObj = kv.Value as object[];
                if (arrObj != null)
                {
                    sb.AppendLine(space + kv.Key + " (Array, Count: " + arrObj.Length + "):");
                    for (int i = 0; i < arrObj.Length; i++)
                    {
                        Dictionary<string, object> d = arrObj[i] as Dictionary<string, object>;
                        if (d != null)
                        {
                            sb.AppendLine(space + "  [" + i + "]:");
                            AppendRawDump(sb, d, indent + 1);
                        }
                        else
                        {
                            sb.AppendLine(space + "  [" + i + "]: " + (arrObj[i] ?? "null"));
                        }
                    }
                    continue;
                }

                sb.AppendLine(space + kv.Key + ": " + (kv.Value ?? "null"));
            }
        }

        public static object DumpText(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;

            string path = (p.Value<string>("path") ?? "").Trim();
            if (string.IsNullOrEmpty(path))
                return Err("path is required", "INVALID_PARAMS");

            try
            {
                var sb = new StringBuilder();
                int count = 0;
                foreach (KeyValuePair<object, object> kv in EnumerateDictionary(GetDataNames(ctx.Bank)))
                {
                    string name = kv.Key as string ?? "";
                    Guid id = kv.Value is Guid ? (Guid)kv.Value : Guid.Empty;
                    object asset;
                    if (!TryGetRef(id, out asset) || asset == null)
                        continue;

                    sb.AppendLine("[Asset]: " + name);
                    sb.AppendLine("[Type]: " + GetAssetType(asset));
                    sb.AppendLine("[ID]: " + id);
                    Dictionary<string, object> raw = GetRawData(asset);
                    if (raw != null)
                    {
                        AppendRawDump(sb, raw, 1);
                    }
                    else
                    {
                        foreach (Dictionary<string, object> f in ReadReflectedFields(asset, 100))
                            sb.AppendLine("    " + f["name"] + ": " + JsonConvert.SerializeObject(f["value"]));
                    }
                    sb.AppendLine(new string('=', 60));
                    count++;
                }

                string fullPath = Path.GetFullPath(path);
                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(fullPath, sb.ToString());

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["path"] = fullPath,
                    ["asset_count"] = count,
                    ["size"] = new FileInfo(fullPath).Length
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "DUMP_FAILED");
            }
        }

        // ---- animation export ----

        private static object ConvertSkeleton(string skeletonName, string skeletonGuid)
        {
            var entry = McpHandlers.ResolveEbxEntry(skeletonName, skeletonGuid);
            if (entry == null)
                throw new InvalidOperationException("Skeleton EBX asset not found: " + skeletonName);
            object ebx = App.AssetManager.GetEbx(entry);
            if (ebx == null)
                throw new InvalidOperationException("Failed to load skeleton EBX");
            object root = GetMember(ebx, "RootObject");

            Type skelType = FindType("AssetBankPlugin.Export.SkeletonAssetExport") ??
                            FindType("AssetBankPlugin.Export.SkeletonAsset");
            if (skelType == null)
                throw new InvalidOperationException("SkeletonAsset converter is not loaded");
            return InvokeStatic(skelType, "ConvertToInternal", new object[] { root });
        }

        public static object ExportAnimations(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;

            string outputDir = (p.Value<string>("output_dir") ?? "").Trim();
            if (string.IsNullOrEmpty(outputDir))
                return Err("output_dir is required", "INVALID_PARAMS");

            string format = (p.Value<string>("format") ?? "seanim").Trim().ToLowerInvariant();
            if (format != "seanim" && format != "smd")
                return Err("format must be seanim or smd", "INVALID_PARAMS");
            Type exporterType = FindType(format == "smd"
                ? "AssetBankPlugin.Export.AnimationExporterSMD"
                : "AssetBankPlugin.Export.AnimationExporterSEANIM");
            if (exporterType == null)
                return Err("Exporter type is not loaded for format " + format, "NOT_SUPPORTED");

            string skeletonName = (p.Value<string>("skeleton") ?? "").Trim();
            if (string.IsNullOrEmpty(skeletonName))
            {
                try
                {
                    Type optType = FindType("AssetBankPlugin.AnimationOptions");
                    if (optType != null)
                    {
                        object opt = Activator.CreateInstance(optType);
                        InvokeMethod(opt, "Load", new object[0]);
                        object sk = GetMember(opt, "ExportSkeletonAsset");
                        if (sk is string)
                            skeletonName = ((string)sk).Trim();
                    }
                }
                catch
                {
                    // Fall through to the explicit error below.
                }
            }
            if (string.IsNullOrEmpty(skeletonName))
                return Err("skeleton is required (or set assetbank_options export_skeleton_asset)", "SKELETON_REQUIRED");

            try
            {
                string fullDir = Path.GetFullPath(outputDir);
                Directory.CreateDirectory(fullDir);
                object skeleton = ConvertSkeleton(skeletonName, "");

                Type animBase = FindType("AssetBankPlugin.Ant.AnimationAsset");
                Dictionary<Guid, string> controllers = BuildControllerMap();

                var idFilter = new HashSet<Guid>();
                JArray idsArr = p["asset_ids"] as JArray;
                if (idsArr != null)
                {
                    foreach (JToken t in idsArr)
                    {
                        if (Guid.TryParse(t.ToString(), out Guid g))
                            idFilter.Add(g);
                    }
                }
                var nameFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                JArray namesArr = p["names"] as JArray;
                if (namesArr != null)
                {
                    foreach (JToken t in namesArr)
                        nameFilter.Add(t.ToString());
                }
                string typeFilter = (p.Value<string>("type") ?? "").Trim();
                int limit = p.Value<int?>("limit") ?? 0;

                var targets = new List<KeyValuePair<string, Guid>>();
                foreach (KeyValuePair<object, object> kv in EnumerateDictionary(GetDataNames(ctx.Bank)))
                {
                    if (!(kv.Value is Guid))
                        continue;
                    string key = kv.Key as string ?? "";
                    Guid id = (Guid)kv.Value;

                    if (idFilter.Count > 0 && !idFilter.Contains(id))
                        continue;
                    if (nameFilter.Count > 0)
                    {
                        object asset;
                        TryGetRef(id, out asset);
                        string assetName = asset != null ? GetAssetName(asset) : "";
                        if (!nameFilter.Contains(key) && !nameFilter.Contains(assetName))
                            continue;
                    }
                    if (!string.IsNullOrEmpty(typeFilter))
                    {
                        object asset;
                        TryGetRef(id, out asset);
                        string assetType = asset != null ? GetAssetType(asset) : "";
                        if (assetType.IndexOf(typeFilter, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                    }
                    targets.Add(new KeyValuePair<string, Guid>(key, id));
                }

                var exported = new List<Dictionary<string, object>>();
                var skipped = new List<Dictionary<string, object>>();
                var errors = new List<Dictionary<string, object>>();
                int processed = 0;

                foreach (KeyValuePair<string, Guid> target in targets)
                {
                    if (limit > 0 && processed >= limit)
                        break;
                    processed++;

                    object asset;
                    if (!TryGetRef(target.Value, out asset) || asset == null)
                    {
                        skipped.Add(new Dictionary<string, object> { ["id"] = target.Value.ToString(), ["name"] = target.Key, ["reason"] = "asset_not_found" });
                        continue;
                    }
                    if (animBase == null || !animBase.IsInstanceOfType(asset))
                    {
                        skipped.Add(new Dictionary<string, object> { ["id"] = target.Value.ToString(), ["name"] = target.Key, ["reason"] = "not_animation_asset", ["type"] = GetAssetType(asset) });
                        continue;
                    }

                    string controllerName;
                    controllers.TryGetValue(target.Value, out controllerName);
                    string exportName = !string.IsNullOrEmpty(controllerName) ? controllerName : target.Key;
                    string originalName = GetAssetName(asset);

                    try
                    {
                        SetMember(asset, "Name", exportName);
                        object dofObj = GetMember(asset, "ChannelToDofAsset");
                        Guid dof = dofObj is Guid ? (Guid)dofObj : Guid.Empty;
                        object channels = InvokeMethod(asset, "GetChannels", new object[] { dof });
                        SetMember(asset, "Channels", channels);

                        int channelCount = channels == null ? 0 : DictionaryCount(channels);
                        if (channelCount == 0)
                        {
                            skipped.Add(new Dictionary<string, object> { ["id"] = target.Value.ToString(), ["name"] = target.Key, ["export_name"] = exportName, ["reason"] = "no_channels" });
                            continue;
                        }

                        object intern = InvokeMethod(asset, "ConvertToInternal", new object[0]);
                        if (intern == null)
                        {
                            skipped.Add(new Dictionary<string, object> { ["id"] = target.Value.ToString(), ["name"] = target.Key, ["export_name"] = exportName, ["reason"] = "convert_to_internal_null" });
                            continue;
                        }

                        object exporter = Activator.CreateInstance(exporterType);
                        InvokeMethod(exporter, "Export", new object[] { intern, skeleton, fullDir });

                        string ext = format == "smd" ? ".smd" : ".seanim";
                        string filePath = Path.Combine(fullDir, exportName + ext);
                        exported.Add(new Dictionary<string, object>
                        {
                            ["id"] = target.Value.ToString(),
                            ["name"] = target.Key,
                            ["export_name"] = exportName,
                            ["file"] = filePath,
                            ["exists"] = File.Exists(filePath),
                            ["channels"] = channelCount
                        });
                    }
                    catch (Exception ex)
                    {
                        errors.Add(new Dictionary<string, object>
                        {
                            ["id"] = target.Value.ToString(),
                            ["name"] = target.Key,
                            ["export_name"] = exportName,
                            ["error"] = Unwrap(ex).Message
                        });
                    }
                    finally
                    {
                        try { SetMember(asset, "Name", originalName); } catch { }
                    }
                }

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["output_dir"] = fullDir,
                    ["format"] = format,
                    ["skeleton"] = skeletonName,
                    ["exported_count"] = exported.Count,
                    ["skipped_count"] = skipped.Count,
                    ["error_count"] = errors.Count,
                    ["exported"] = exported,
                    ["skipped"] = skipped,
                    ["errors"] = errors
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "EXPORT_FAILED");
            }
        }

        // ---- animation import ----

        private static Type LoadAssimpType(string fullName)
        {
            Type t = FindType(fullName);
            if (t != null)
                return t;

            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "AssimpNet", StringComparison.OrdinalIgnoreCase))
                {
                    t = asm.GetType(fullName, false);
                    if (t != null)
                        return t;
                }
            }

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string dll = Path.Combine(baseDir, "AssimpNet.dll");
                if (File.Exists(dll))
                {
                    Assembly asm = Assembly.LoadFrom(dll);
                    return asm.GetType(fullName, false);
                }
            }
            catch
            {
                // Reported by the caller.
            }
            return null;
        }

        public static object ImportAnimation(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;
            if (ctx.Variant != "bfn")
                return Err("Animation import requires the BfN AssetBankPlugin variant", "NOT_SUPPORTED");
            if (ctx.DirtyIds.Count > 0)
                return Err("Bank has unsaved property edits; call assetbank_save first", "PENDING_EDITS");

            object asset;
            Guid id;
            string displayName;
            if (!TryResolveAsset(p, ctx, true, out asset, out id, out displayName, out error))
                return error;

            Type vbrType = FindType("AssetBankPlugin.Ant.VbrAnimationAsset");
            if (vbrType == null || !vbrType.IsInstanceOfType(asset))
                return Err("Asset is not a VbrAnimationAsset: " + displayName + " (" + GetAssetType(asset) + ")", "UNSUPPORTED_ASSET_TYPE");

            string path = (p.Value<string>("path") ?? "").Trim();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return Err("path must point to an existing FBX/DAE/GLTF file", "INVALID_PARAMS");
            float maxRot = p.Value<float?>("max_rot_err_pct") ?? 0.42f;
            float maxTrans = p.Value<float?>("max_trans_err_pct") ?? 0.42f;
            float maxTraj = p.Value<float?>("max_traj_err_pct") ?? 0.42f;

            try
            {
                object channels = null;
                object ordered = GetMember(asset, "OrderedChannels");
                int orderedCount = 0;
                ICollection orderedColl = ordered as ICollection;
                if (orderedColl != null)
                    orderedCount = orderedColl.Count;
                if (orderedCount == 0)
                {
                    object dofObj = GetMember(asset, "ChannelToDofAsset");
                    Guid dof = dofObj is Guid ? (Guid)dofObj : Guid.Empty;
                    channels = InvokeMethod(asset, "GetChannels", new object[] { dof });
                    SetMember(asset, "Channels", channels);
                }

                Type assimpCtxType = LoadAssimpType("Assimp.AssimpContext");
                Type ppsType = LoadAssimpType("Assimp.PostProcessSteps");
                if (assimpCtxType == null || ppsType == null)
                    return Err("AssimpNet is not available in this editor", "PLUGIN_MISSING");

                object scene;
                object ctxObj = Activator.CreateInstance(assimpCtxType);
                try
                {
                    MethodInfo importFile = null;
                    foreach (MethodInfo mi in assimpCtxType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (mi.Name != "ImportFile")
                            continue;
                        ParameterInfo[] ps = mi.GetParameters();
                        if (ps.Length == 2 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == ppsType)
                        {
                            importFile = mi;
                            break;
                        }
                    }
                    if (importFile == null)
                        return Err("Assimp ImportFile(string, PostProcessSteps) not found", "IMPORT_FAILED");

                    object none = Enum.ToObject(ppsType, 0);
                    try
                    {
                        scene = importFile.Invoke(ctxObj, new object[] { path, none });
                    }
                    catch (TargetInvocationException ex)
                    {
                        throw Unwrap(ex);
                    }
                }
                finally
                {
                    IDisposable disposable = ctxObj as IDisposable;
                    if (disposable != null)
                        disposable.Dispose();
                }

                if (scene == null)
                    return Err("Assimp returned no scene for " + path, "IMPORT_FAILED");

                Type importerType = FindType("AssetBankPlugin.Import.AnimationImporter");
                if (importerType == null)
                    return Err("AnimationImporter is not loaded", "NOT_SUPPORTED");
                object classes2 = GetClasses2(ctx);

                object[] importArgs = { scene, ctx.Bytes, asset, classes2, ctx.BigEndian, maxRot, maxTrans, maxTraj };
                MethodInfo importMethod = null;
                foreach (MethodInfo mi in importerType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (mi.Name != "Import")
                        continue;
                    ParameterInfo[] ps = mi.GetParameters();
                    if (ps.Length != importArgs.Length)
                        continue;
                    bool match = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (importArgs[i] != null && !ps[i].ParameterType.IsInstanceOfType(importArgs[i]))
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match)
                    {
                        importMethod = mi;
                        break;
                    }
                }
                if (importMethod == null)
                    return Err("AnimationImporter.Import overload not found", "IMPORT_FAILED");

                byte[] newBytes;
                try
                {
                    newBytes = (byte[])importMethod.Invoke(null, importArgs);
                }
                catch (TargetInvocationException ex)
                {
                    throw Unwrap(ex);
                }
                if (newBytes == null || newBytes.Length == 0)
                    return Err("AnimationImporter returned empty bank bytes", "IMPORT_FAILED");

                object newBank;
                string variant;
                ParseBank(newBytes, ctx.BundleId, out newBank, out variant);

                int sizeBefore = ctx.Bytes.Length;
                WriteContextBytes(ctx, newBytes);

                ctx.Bytes = newBytes;
                ctx.Bank = newBank;
                ctx.Variant = variant;
                ctx.DirtyIds.Clear();
                ctx.DirtyOrder.Clear();
                ctx.BytesDirty = false;

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["id"] = id.ToString(),
                    ["name"] = displayName,
                    ["source_file"] = Path.GetFullPath(path),
                    ["written"] = true,
                    ["size_before"] = sizeBefore,
                    ["size_after"] = newBytes.Length
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "IMPORT_FAILED");
            }
        }

        // ---- ActorController animation asset key editing ----

        private sealed class AnimKeyEntry
        {
            public int TrackIndex;
            public int AnimIndex;
            public int AssetOffset;
            public ulong Key;
        }

        private static List<AnimKeyEntry> ScanAnimKeyEntries(byte[] bytes, int secStart, bool big)
        {
            var entries = new List<AnimKeyEntry>();
            int tracksCount = (int)ReadU32(bytes, secStart + 64, big);
            if (tracksCount <= 0 || tracksCount > 200000)
                return entries;

            int tracksPtrField = secStart + 68;
            if (tracksPtrField + 8 > bytes.Length)
                return entries;
            long d1 = Decode60Bit(ReadU64(bytes, tracksPtrField, big));
            int tHeap = (int)(tracksPtrField + d1);

            for (int t = 0; t < tracksCount; t++)
            {
                int trackRef = tHeap + t * 8;
                if (trackRef + 8 > bytes.Length)
                    break;
                long d2 = Decode60Bit(ReadU64(bytes, trackRef, big));
                int trackStart = (int)(trackRef + d2);
                if (trackStart < 0 || trackStart + 52 + 4 > bytes.Length)
                    break;
                int animsCount = (int)ReadU32(bytes, trackStart + 52, big);
                if (animsCount < 0 || animsCount > 1000000)
                    continue;

                int animsPtrField = trackStart + 56;
                if (animsPtrField + 8 > bytes.Length)
                    break;
                long d3 = Decode60Bit(ReadU64(bytes, animsPtrField, big));
                int aHeap = (int)(animsPtrField + d3);

                for (int a = 0; a < animsCount; a++)
                {
                    int animRef = aHeap + a * 8;
                    if (animRef + 8 > bytes.Length)
                        break;
                    long d4 = Decode60Bit(ReadU64(bytes, animRef, big));
                    int animStart = (int)(animRef + d4);
                    int assetOffset = animStart + 32;
                    if (assetOffset < 0 || assetOffset + 8 > bytes.Length)
                        break;
                    entries.Add(new AnimKeyEntry
                    {
                        TrackIndex = t,
                        AnimIndex = a,
                        AssetOffset = assetOffset,
                        Key = ReadU64(bytes, assetOffset, big)
                    });
                }
            }
            return entries;
        }

        private static Dictionary<string, object> AnimKeyEntryToDict(AnimKeyEntry e)
        {
            Guid g = KeyToGuid(e.Key);
            var d = new Dictionary<string, object>
            {
                ["track_index"] = e.TrackIndex,
                ["anim_index"] = e.AnimIndex,
                ["offset"] = e.AssetOffset,
                ["key_hex"] = e.Key.ToString("X16"),
                ["guid"] = g.ToString()
            };
            object target;
            if (TryGetRef(g, out target) && target != null)
            {
                d["resolved_name"] = GetAssetName(target);
                d["resolved_type"] = GetAssetType(target);
            }
            return d;
        }

        private static bool TryFindActorControllerSection(BankContext ctx, Guid id, out int secStart, out string error)
        {
            secStart = FindDat2SectionStart(ctx.Bytes, ActorControllerTypeHash, GuidToKey(id), 48, ctx.BigEndian);
            if (secStart < 0)
            {
                error = "Could not find ActorControllerAsset section in bank bytes";
                return false;
            }
            error = null;
            return true;
        }

        public static object ListAnimAssets(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;
            if (ctx.Variant != "bfn")
                return Err("ActorController track editing requires the BfN AssetBankPlugin variant", "NOT_SUPPORTED");

            object asset;
            Guid id;
            string displayName;
            if (!TryResolveAsset(p, ctx, true, out asset, out id, out displayName, out error))
                return error;

            string type = GetAssetType(asset);
            if (type != "ActorControllerAsset")
                return Err("Asset is not an ActorControllerAsset: " + displayName + " (" + type + ")", "UNSUPPORTED_ASSET_TYPE");

            try
            {
                int secStart;
                string err;
                if (!TryFindActorControllerSection(ctx, id, out secStart, out err))
                    return Err(err, "SECTION_NOT_FOUND");

                List<AnimKeyEntry> entries = ScanAnimKeyEntries(ctx.Bytes, secStart, ctx.BigEndian);
                var rows = new List<Dictionary<string, object>>();
                foreach (AnimKeyEntry e in entries)
                    rows.Add(AnimKeyEntryToDict(e));

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["id"] = id.ToString(),
                    ["name"] = displayName,
                    ["section_start"] = secStart,
                    ["count"] = rows.Count,
                    ["entries"] = rows
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "LIST_FAILED");
            }
        }

        public static object EditAnimAssets(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;
            if (ctx.Variant != "bfn")
                return Err("ActorController track editing requires the BfN AssetBankPlugin variant", "NOT_SUPPORTED");
            if (ctx.DirtyIds.Count > 0)
                return Err("Bank has unsaved property edits; call assetbank_save first", "PENDING_EDITS");

            object asset;
            Guid id;
            string displayName;
            if (!TryResolveAsset(p, ctx, true, out asset, out id, out displayName, out error))
                return error;

            string type = GetAssetType(asset);
            if (type != "ActorControllerAsset")
                return Err("Asset is not an ActorControllerAsset: " + displayName + " (" + type + ")", "UNSUPPORTED_ASSET_TYPE");

            JArray edits = p["edits"] as JArray;
            if (edits == null || edits.Count == 0)
                return Err("edits must be a non-empty list of {track_index, anim_index, guid or key_hex}", "INVALID_PARAMS");

            try
            {
                int secStart;
                string err;
                if (!TryFindActorControllerSection(ctx, id, out secStart, out err))
                    return Err(err, "SECTION_NOT_FOUND");

                List<AnimKeyEntry> entries = ScanAnimKeyEntries(ctx.Bytes, secStart, ctx.BigEndian);
                byte[] patched = (byte[])ctx.Bytes.Clone();
                int changed = 0;
                var applied = new List<Dictionary<string, object>>();

                foreach (JToken editToken in edits)
                {
                    JObject edit = editToken as JObject;
                    if (edit == null)
                        return Err("each edit must be an object", "INVALID_PARAMS");
                    int track = edit.Value<int?>("track_index") ?? -1;
                    int anim = edit.Value<int?>("anim_index") ?? -1;
                    AnimKeyEntry entry = null;
                    foreach (AnimKeyEntry candidate in entries)
                    {
                        if (candidate.TrackIndex == track && candidate.AnimIndex == anim)
                        {
                            entry = candidate;
                            break;
                        }
                    }
                    if (entry == null)
                        return Err("No track/animation entry at track " + track + ", anim " + anim, "NOT_FOUND");

                    string guidText = edit.Value<string>("guid");
                    string keyText = edit.Value<string>("key_hex");
                    ulong newKey;
                    if (!string.IsNullOrEmpty(guidText))
                    {
                        if (!Guid.TryParse(guidText, out Guid g))
                            return Err("invalid guid: " + guidText, "INVALID_PARAMS");
                        newKey = GuidToKey(g);
                    }
                    else if (!string.IsNullOrEmpty(keyText))
                    {
                        if (!ulong.TryParse(keyText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out newKey))
                            return Err("invalid key_hex: " + keyText, "INVALID_PARAMS");
                    }
                    else
                    {
                        return Err("each edit requires guid or key_hex", "INVALID_PARAMS");
                    }

                    if (newKey != entry.Key)
                    {
                        WriteU64(patched, entry.AssetOffset, newKey, ctx.BigEndian);
                        entry.Key = newKey;
                        changed++;
                        applied.Add(new Dictionary<string, object>
                        {
                            ["track_index"] = track,
                            ["anim_index"] = anim,
                            ["offset"] = entry.AssetOffset,
                            ["key_hex"] = newKey.ToString("X16"),
                            ["guid"] = KeyToGuid(newKey).ToString()
                        });
                    }
                }

                if (changed == 0)
                {
                    return new Dictionary<string, object>
                    {
                        ["success"] = true,
                        ["bank_id"] = ctx.Id,
                        ["changed"] = 0,
                        ["written"] = false,
                        ["entries"] = entries.Select(AnimKeyEntryToDict).Cast<object>().ToList()
                    };
                }

                object newBank;
                string variant;
                ParseBank(patched, ctx.BundleId, out newBank, out variant);
                WriteContextBytes(ctx, patched);

                ctx.Bytes = patched;
                ctx.Bank = newBank;
                ctx.Variant = variant;
                ctx.BytesDirty = false;

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["changed"] = changed,
                    ["written"] = true,
                    ["applied"] = applied,
                    ["entries"] = entries.Select(AnimKeyEntryToDict).Cast<object>().ToList()
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "EDIT_FAILED");
            }
        }

        // ---- reference loading / options / cache ----

        private static object GetBundleEntry(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            foreach (object bundle in App.AssetManager.EnumerateBundles())
            {
                string bn = Convert.ToString(GetMember(bundle, "Name"), CultureInfo.InvariantCulture);
                if (string.Equals(bn, name, StringComparison.OrdinalIgnoreCase))
                    return bundle;
            }
            return null;
        }

        private static void LoadBanksInBundle(object bundle)
        {
            Type defType = FindType("AssetBankPlugin.AntStateAssetDefinition");
            if (defType == null)
                throw new InvalidOperationException("AntStateAssetDefinition is not loaded");
            InvokeStatic(defType, "LoadAntStateFromBundle", new object[] { bundle });
        }

        private static void LoadContextual(object entry)
        {
            Type defType = FindType("AssetBankPlugin.AntStateAssetDefinition");
            if (defType == null)
                throw new InvalidOperationException("AntStateAssetDefinition is not loaded");

            MethodInfo contextual = defType.GetMethod("LoadContextualBanks", BindingFlags.Public | BindingFlags.Static);
            if (contextual != null)
            {
                try
                {
                    contextual.Invoke(null, new object[] { entry });
                }
                catch (TargetInvocationException ex)
                {
                    throw Unwrap(ex);
                }
                return;
            }

            string bundleName = null;
            object bundlesObj = GetMember(entry, "Bundles");
            IEnumerable bundles = bundlesObj as IEnumerable;
            if (bundles != null)
            {
                foreach (object b in bundles)
                {
                    object be = App.AssetManager.GetBundleEntry(Convert.ToInt32(b, CultureInfo.InvariantCulture));
                    bundleName = Convert.ToString(GetMember(be, "Name"), CultureInfo.InvariantCulture);
                    break;
                }
            }
            if (string.IsNullOrEmpty(bundleName))
                return;
            string prefix = bundleName.Contains("/")
                ? bundleName.Substring(0, bundleName.LastIndexOf('/') + 1)
                : bundleName;

            foreach (object bundle in App.AssetManager.EnumerateBundles())
            {
                string name = Convert.ToString(GetMember(bundle, "Name"), CultureInfo.InvariantCulture);
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    LoadBanksInBundle(bundle);
            }
        }

        public static object LoadReferenceBanks(JObject p)
        {
            if (!IsPluginLoaded())
                return Err("AssetBankPlugin is not loaded in this editor", "PLUGIN_MISSING");
            if (App.AssetManager == null)
                return Err("AssetManager not ready", "NOT_READY");

            int loadedBanks = 0;
            int loadedBundles = 0;
            var errors = new List<Dictionary<string, object>>();
            bool didWork = false;

            try
            {
                string contextualFor = (p.Value<string>("contextual_for") ?? "").Trim();
                if (!string.IsNullOrEmpty(contextualFor))
                {
                    didWork = true;
                    var entry = McpHandlers.ResolveEbxEntry(contextualFor, contextualFor);
                    if (entry == null)
                    {
                        errors.Add(new Dictionary<string, object> { ["contextual_for"] = contextualFor, ["error"] = "EBX asset not found" });
                    }
                    else
                    {
                        LoadContextual(entry);
                        loadedBundles++;
                    }
                }

                JArray banks = p["banks"] as JArray;
                if (banks != null)
                {
                    foreach (JToken t in banks)
                    {
                        didWork = true;
                        string token = t.ToString().Trim();
                        if (string.IsNullOrEmpty(token))
                            continue;
                        try
                        {
                            var entry = McpHandlers.ResolveEbxEntry(token, token);
                            if (entry != null)
                            {
                                BankSource source = ReadBankSourceFromEbx(entry);
                                object bank;
                                string variant;
                                ParseBank(source.Bytes, source.BundleId, out bank, out variant);
                                loadedBanks++;
                                continue;
                            }

                            BankSource resSource = null;
                            try { resSource = ReadBankSourceFromRes(token, token); } catch { }
                            if (resSource != null)
                            {
                                object bank;
                                string variant;
                                ParseBank(resSource.Bytes, resSource.BundleId, out bank, out variant);
                                loadedBanks++;
                                continue;
                            }
                            errors.Add(new Dictionary<string, object> { ["bank"] = token, ["error"] = "EBX/RES asset not found" });
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new Dictionary<string, object> { ["bank"] = token, ["error"] = Unwrap(ex).Message });
                        }
                    }
                }

                var bundleNames = new List<string>();
                string singleBundle = (p.Value<string>("bundle") ?? "").Trim();
                if (!string.IsNullOrEmpty(singleBundle))
                    bundleNames.Add(singleBundle);
                JArray bundlesArr = p["bundles"] as JArray;
                if (bundlesArr != null)
                {
                    foreach (JToken t in bundlesArr)
                    {
                        string s = t.ToString().Trim();
                        if (!string.IsNullOrEmpty(s))
                            bundleNames.Add(s);
                    }
                }

                foreach (string bn in bundleNames)
                {
                    didWork = true;
                    try
                    {
                        object bundle = GetBundleEntry(bn);
                        if (bundle == null)
                            errors.Add(new Dictionary<string, object> { ["bundle"] = bn, ["error"] = "Bundle not found" });
                        else
                        {
                            LoadBanksInBundle(bundle);
                            loadedBundles++;
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add(new Dictionary<string, object> { ["bundle"] = bn, ["error"] = Unwrap(ex).Message });
                    }
                }

                bool allBundles = p.Value<bool?>("all_bundles") ?? false;
                string prefix = (p.Value<string>("prefix") ?? "").Trim();
                if (allBundles || !string.IsNullOrEmpty(prefix))
                {
                    didWork = true;
                    foreach (object bundle in App.AssetManager.EnumerateBundles())
                    {
                        string bn = Convert.ToString(GetMember(bundle, "Name"), CultureInfo.InvariantCulture);
                        if (!string.IsNullOrEmpty(prefix) && !bn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        try
                        {
                            LoadBanksInBundle(bundle);
                            loadedBundles++;
                        }
                        catch (Exception ex)
                        {
                            if (errors.Count < 50)
                                errors.Add(new Dictionary<string, object> { ["bundle"] = bn, ["error"] = Unwrap(ex).Message });
                        }
                    }
                }

                if (!didWork)
                    return Err("Specify banks, bundle(s), all_bundles, prefix or contextual_for", "INVALID_PARAMS");

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["loaded_banks"] = loadedBanks,
                    ["loaded_bundles"] = loadedBundles,
                    ["error_count"] = errors.Count,
                    ["errors"] = errors,
                    ["antref_count"] = RefSnapshot().Count
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "LOAD_FAILED");
            }
        }

        public static object Options(JObject p)
        {
            if (!IsPluginLoaded())
                return Err("AssetBankPlugin is not loaded in this editor", "PLUGIN_MISSING");
            Type optType = FindType("AssetBankPlugin.AnimationOptions");
            if (optType == null)
                return Err("AnimationOptions type is not loaded", "NOT_SUPPORTED");

            try
            {
                object opt = Activator.CreateInstance(optType);
                InvokeMethod(opt, "Load", new object[0]);

                bool changed = false;
                if (p["export_skeleton_asset"] != null && p["export_skeleton_asset"].Type != JTokenType.Null)
                {
                    SetMember(opt, "ExportSkeletonAsset", p.Value<string>("export_skeleton_asset") ?? "");
                    changed = true;
                }
                if (p["use_cache"] != null && p["use_cache"].Type != JTokenType.Null)
                {
                    SetMember(opt, "UseCache", p.Value<bool>("use_cache"));
                    changed = true;
                }
                if (changed)
                    InvokeMethod(opt, "Save", new object[0]);

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["export_skeleton_asset"] = GetMember(opt, "ExportSkeletonAsset") ?? "",
                    ["use_cache"] = GetMember(opt, "UseCache") ?? false,
                    ["changed"] = changed
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "OPTIONS_FAILED");
            }
        }

        private static string DefaultStateCachePath()
        {
            return "Caches/" + (ProfilesLibrary.ProfileName ?? "profile") + "_antstate.cache";
        }

        private static string DefaultMapCachePath()
        {
            return "Caches/" + (ProfilesLibrary.ProfileName ?? "profile") + "_antref.cache";
        }

        public static object CacheTool(JObject p)
        {
            if (!IsPluginLoaded())
                return Err("AssetBankPlugin is not loaded in this editor", "PLUGIN_MISSING");
            Type cacheType = FindType("AssetBankPlugin.Cache");
            if (cacheType == null)
                return Err("Cache type is not loaded", "NOT_SUPPORTED");

            string action = (p.Value<string>("action") ?? "stats").Trim().ToLowerInvariant();
            string statePath = (p.Value<string>("state_path") ?? "").Trim();
            string mapPath = (p.Value<string>("map_path") ?? "").Trim();
            if (string.IsNullOrEmpty(statePath))
                statePath = DefaultStateCachePath();
            if (string.IsNullOrEmpty(mapPath))
                mapPath = DefaultMapCachePath();

            try
            {
                if (action == "read")
                {
                    bool stateRead = false;
                    bool mapRead = false;
                    if (File.Exists(statePath))
                    {
                        InvokeStatic(cacheType, "ReadState", new object[] { statePath });
                        stateRead = true;
                    }
                    if (File.Exists(mapPath))
                    {
                        InvokeStatic(cacheType, "ReadMap", new object[] { mapPath });
                        mapRead = true;
                    }
                    return new Dictionary<string, object>
                    {
                        ["success"] = true,
                        ["action"] = action,
                        ["state_path"] = statePath,
                        ["map_path"] = mapPath,
                        ["state_read"] = stateRead,
                        ["map_read"] = mapRead,
                        ["state_bundle_indices"] = DictionaryCount(GetStaticMember(cacheType, "AntStateBundleIndices")),
                        ["ant_ref_map"] = DictionaryCount(GetStaticMember(cacheType, "AntRefMap"))
                    };
                }

                if (action == "write")
                {
                    string stateDir = Path.GetDirectoryName(Path.GetFullPath(statePath));
                    if (!string.IsNullOrEmpty(stateDir))
                        Directory.CreateDirectory(stateDir);
                    string mapDir = Path.GetDirectoryName(Path.GetFullPath(mapPath));
                    if (!string.IsNullOrEmpty(mapDir))
                        Directory.CreateDirectory(mapDir);
                    InvokeStatic(cacheType, "WriteState", new object[] { statePath });
                    InvokeStatic(cacheType, "WriteMap", new object[] { mapPath });
                    return new Dictionary<string, object>
                    {
                        ["success"] = true,
                        ["action"] = action,
                        ["state_path"] = statePath,
                        ["map_path"] = mapPath,
                        ["state_bytes"] = new FileInfo(statePath).Length,
                        ["map_bytes"] = new FileInfo(mapPath).Length
                    };
                }

                if (action == "stats")
                {
                    return new Dictionary<string, object>
                    {
                        ["success"] = true,
                        ["action"] = action,
                        ["state_bundle_indices"] = DictionaryCount(GetStaticMember(cacheType, "AntStateBundleIndices")),
                        ["ant_ref_map"] = DictionaryCount(GetStaticMember(cacheType, "AntRefMap")),
                        ["state_path"] = statePath,
                        ["map_path"] = mapPath
                    };
                }

                return Err("action must be read, write or stats", "INVALID_PARAMS");
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "CACHE_FAILED");
            }
        }

        // ---- reference tree / inspect ----

        private static readonly HashSet<string> TreeSkipKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "__name", "__guid", "__key", "__base", "__typeHash"
        };

        private static void CollectRefsFromValue(object val, string prefix, List<KeyValuePair<string, Guid>> refs, int depth)
        {
            if (val == null || depth > 24)
                return;

            Guid g;
            if (TryExtractGuid(val, out g) && g != Guid.Empty)
            {
                refs.Add(new KeyValuePair<string, Guid>(prefix, g));
                return;
            }

            IDictionary dict = val as IDictionary;
            if (dict != null)
            {
                foreach (KeyValuePair<object, object> kv in EnumerateDictionary(dict))
                {
                    string key = kv.Key as string ?? Convert.ToString(kv.Key, CultureInfo.InvariantCulture);
                    if (TreeSkipKeys.Contains(key))
                        continue;
                    string full = string.IsNullOrEmpty(prefix) ? key : prefix + "." + key;
                    CollectRefsFromValue(kv.Value, full, refs, depth + 1);
                }
                return;
            }

            IEnumerable en = val as IEnumerable;
            if (en != null && !(val is string))
            {
                int i = 0;
                foreach (object item in en)
                {
                    CollectRefsFromValue(item, prefix + "[" + i + "]", refs, depth + 1);
                    i++;
                }
            }
        }

        private static List<KeyValuePair<string, Guid>> CollectAssetRefs(object asset)
        {
            var refs = new List<KeyValuePair<string, Guid>>();
            Dictionary<string, object> raw = GetRawData(asset);
            if (raw != null)
            {
                foreach (KeyValuePair<string, object> kv in raw)
                {
                    if (TreeSkipKeys.Contains(kv.Key))
                        continue;
                    CollectRefsFromValue(kv.Value, kv.Key, refs, 0);
                }
                return refs;
            }

            for (Type t = asset.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (PropertyInfo pi in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (pi.GetIndexParameters().Length != 0)
                        continue;
                    if (pi.Name == "Name" || pi.Name == "ID" || pi.Name == "Bank" || pi.Name == "AssetType" || pi.Name == "RawData")
                        continue;
                    object val = null;
                    try { val = pi.GetValue(asset, null); } catch { continue; }
                    CollectRefsFromValue(val, pi.Name, refs, 0);
                }
                foreach (FieldInfo fi in t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (fi.Name.Contains("<"))
                        continue;
                    object val = null;
                    try { val = fi.GetValue(asset); } catch { continue; }
                    CollectRefsFromValue(val, fi.Name, refs, 0);
                }
            }
            return refs;
        }

        private static Guid RawKeyGuid(object asset)
        {
            Dictionary<string, object> raw = GetRawData(asset);
            if (raw == null)
                return Guid.Empty;
            object v;
            if (raw.TryGetValue("__key", out v) || raw.TryGetValue("__guid", out v))
            {
                Guid g;
                if (TryExtractGuid(v, out g))
                    return g;
            }
            return Guid.Empty;
        }

        public static object ResolveRef(JObject p)
        {
            if (!IsPluginLoaded())
                return Err("AssetBankPlugin is not loaded in this editor", "PLUGIN_MISSING");

            string guidText = (p.Value<string>("guid") ?? "").Trim();
            if (!Guid.TryParse(guidText, out Guid id))
                return Err("guid is required and must be a GUID", "INVALID_PARAMS");

            object asset;
            bool found = TryGetRef(id, out asset);
            object mappedObj;
            Guid? mapped = null;
            if (TryDictionaryLookup(GetInternalRefsObject(), id, out mappedObj) && mappedObj is Guid)
                mapped = (Guid)mappedObj;

            var result = new Dictionary<string, object>
            {
                ["success"] = true,
                ["guid"] = id.ToString(),
                ["found"] = found,
                ["internal_guid"] = mapped.HasValue ? mapped.Value.ToString() : null
            };
            if (found && asset != null)
            {
                result["asset"] = new Dictionary<string, object>
                {
                    ["id"] = GetAssetId(asset).ToString(),
                    ["name"] = GetAssetName(asset),
                    ["type"] = GetAssetType(asset)
                };
            }

            BankContext ctx = null;
            Dictionary<string, object> error;
            if (TryGetContext(p, out ctx, out error))
            {
                string dataName = DataNameForId(ctx, id);
                if (dataName != null)
                    result["data_name"] = dataName;
            }
            return result;
        }

        private sealed class TreeGraphBuilder
        {
            public readonly List<Dictionary<string, object>> Nodes = new List<Dictionary<string, object>>();
            public readonly List<Dictionary<string, object>> Edges = new List<Dictionary<string, object>>();
            public bool Truncated;
            private readonly Dictionary<Guid, int> _nodeDepths = new Dictionary<Guid, int>();
            private readonly HashSet<string> _edgeSet = new HashSet<string>();
            private readonly int _limit;

            public TreeGraphBuilder(int limit)
            {
                _limit = limit;
            }

            public void AddNode(object asset, int depth)
            {
                Guid key = GetAssetId(asset);
                if (key == Guid.Empty || _nodeDepths.ContainsKey(key))
                    return;
                if (Nodes.Count >= _limit)
                {
                    Truncated = true;
                    return;
                }
                _nodeDepths[key] = depth;
                Nodes.Add(new Dictionary<string, object>
                {
                    ["id"] = key.ToString(),
                    ["name"] = GetAssetName(asset),
                    ["type"] = GetAssetType(asset),
                    ["depth"] = depth
                });
            }

            public void AddEdge(object from, object to, string field)
            {
                Guid fromId = GetAssetId(from);
                Guid toId = GetAssetId(to);
                if (fromId == Guid.Empty || toId == Guid.Empty)
                    return;
                string sig = fromId + "|" + toId + "|" + field;
                if (!_edgeSet.Add(sig))
                    return;
                Edges.Add(new Dictionary<string, object>
                {
                    ["from"] = fromId.ToString(),
                    ["to"] = toId.ToString(),
                    ["field"] = field
                });
            }
        }

        public static object GetTree(JObject p)
        {
            BankContext ctx;
            Dictionary<string, object> error;
            if (!TryGetContext(p, out ctx, out error))
                return error;

            object root;
            Guid rootId;
            string rootDisplay;
            if (!TryResolveAsset(p, ctx, false, out root, out rootId, out rootDisplay, out error))
                return error;
            if (root == null)
                return Err("Root asset is null", "NOT_FOUND");

            int forwardDepth = Math.Max(0, Math.Min(20, p.Value<int?>("forward_depth") ?? 2));
            int backwardDepth = Math.Max(0, Math.Min(20, p.Value<int?>("backward_depth") ?? 1));
            int limit = Math.Max(1, Math.Min(2000, p.Value<int?>("limit") ?? 200));

            try
            {
                List<KeyValuePair<Guid, object>> snapshot = RefSnapshot();
                var allById = new Dictionary<Guid, object>();
                var uniqueAssets = new List<object>();
                var seenAssets = new HashSet<object>();
                foreach (KeyValuePair<Guid, object> kv in snapshot)
                {
                    if (kv.Value == null)
                        continue;
                    if (!allById.ContainsKey(kv.Key))
                        allById[kv.Key] = kv.Value;
                    Guid assetId = GetAssetId(kv.Value);
                    if (assetId != Guid.Empty && !allById.ContainsKey(assetId))
                        allById[assetId] = kv.Value;
                    Guid rawGuid = RawKeyGuid(kv.Value);
                    if (rawGuid != Guid.Empty && !allById.ContainsKey(rawGuid))
                        allById[rawGuid] = kv.Value;
                    if (seenAssets.Add(kv.Value))
                        uniqueAssets.Add(kv.Value);
                }
                Guid rootAssetId = GetAssetId(root);
                if (rootAssetId == Guid.Empty)
                    rootAssetId = rootId;

                var outgoing = new Dictionary<object, List<KeyValuePair<string, Guid>>>();
                var reverse = new Dictionary<object, List<KeyValuePair<object, string>>>();
                foreach (object a in uniqueAssets)
                {
                    List<KeyValuePair<string, Guid>> refs = CollectAssetRefs(a);
                    outgoing[a] = refs;
                    foreach (KeyValuePair<string, Guid> r in refs)
                    {
                        object target;
                        if (!allById.TryGetValue(r.Value, out target) || target == null || ReferenceEquals(target, a))
                            continue;
                        List<KeyValuePair<object, string>> list;
                        if (!reverse.TryGetValue(target, out list))
                        {
                            list = new List<KeyValuePair<object, string>>();
                            reverse[target] = list;
                        }
                        list.Add(new KeyValuePair<object, string>(a, r.Key));
                    }
                }

                var graph = new TreeGraphBuilder(limit);
                graph.AddNode(root, 0);
                if (forwardDepth > 0)
                {
                    var queue = new Queue<KeyValuePair<object, int>>();
                    queue.Enqueue(new KeyValuePair<object, int>(root, 0));
                    while (queue.Count > 0)
                    {
                        KeyValuePair<object, int> cur = queue.Dequeue();
                        if (cur.Value >= forwardDepth)
                            continue;
                        List<KeyValuePair<string, Guid>> refs;
                        if (!outgoing.TryGetValue(cur.Key, out refs))
                            continue;
                        foreach (KeyValuePair<string, Guid> r in refs)
                        {
                            object target;
                            if (!allById.TryGetValue(r.Value, out target) || target == null || ReferenceEquals(target, cur.Key))
                                continue;
                            int before = graph.Nodes.Count;
                            graph.AddNode(target, cur.Value + 1);
                            graph.AddEdge(cur.Key, target, r.Key);
                            if (graph.Nodes.Count > before)
                                queue.Enqueue(new KeyValuePair<object, int>(target, cur.Value + 1));
                        }
                        if (graph.Truncated)
                            break;
                    }
                }

                if (backwardDepth > 0)
                {
                    var queue = new Queue<KeyValuePair<object, int>>();
                    queue.Enqueue(new KeyValuePair<object, int>(root, 0));
                    while (queue.Count > 0)
                    {
                        KeyValuePair<object, int> cur = queue.Dequeue();
                        if (cur.Value >= backwardDepth)
                            continue;
                        List<KeyValuePair<object, string>> referers;
                        if (!reverse.TryGetValue(cur.Key, out referers))
                            continue;
                        foreach (KeyValuePair<object, string> r in referers)
                        {
                            int before = graph.Nodes.Count;
                            graph.AddNode(r.Key, -(cur.Value + 1));
                            graph.AddEdge(r.Key, cur.Key, r.Value);
                            if (graph.Nodes.Count > before)
                                queue.Enqueue(new KeyValuePair<object, int>(r.Key, cur.Value + 1));
                        }
                        if (graph.Truncated)
                            break;
                    }
                }

                return new Dictionary<string, object>
                {
                    ["success"] = true,
                    ["bank_id"] = ctx.Id,
                    ["root_id"] = rootAssetId.ToString(),
                    ["root_name"] = GetAssetName(root),
                    ["root_type"] = GetAssetType(root),
                    ["node_count"] = graph.Nodes.Count,
                    ["edge_count"] = graph.Edges.Count,
                    ["truncated"] = graph.Truncated,
                    ["nodes"] = graph.Nodes,
                    ["edges"] = graph.Edges
                };
            }
            catch (Exception ex)
            {
                return Err(Unwrap(ex).Message, "TREE_FAILED");
            }
        }
    }
}
