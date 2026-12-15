using FrostySdk;
using FrostySdk.Ebx;
using FrostySdk.IO;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Globalization;
using System.Reflection;

namespace FrostyMcpPlugin.Bridge
{
    /// <summary>
    /// Single place for BoxedValueRef handling. The class stores Type/Value
    /// privately (getters only, SetValue/ctor to write), and ToString() only
    /// names the boxed type, so every tool that reads or writes it must go
    /// through these helpers instead of guessing property names or ToString().
    /// </summary>
    internal static class BoxedValueUtil
    {
        internal static bool IsBoxedType(Type type)
        {
            return type == typeof(BoxedValueRef) || type.Name == "BoxedValueRef";
        }

        // Scalar conversion for boxed payloads. Unknown types throw so callers
        // can surface an error instead of writing null.
        internal static object ConvertScalar(string text, string boxedType)
        {
            switch (boxedType)
            {
                case "Int32": return Convert.ToInt32(text, CultureInfo.InvariantCulture);
                case "UInt32": return Convert.ToUInt32(text, CultureInfo.InvariantCulture);
                case "Int64": return Convert.ToInt64(text, CultureInfo.InvariantCulture);
                case "UInt64": return Convert.ToUInt64(text, CultureInfo.InvariantCulture);
                case "Int16": return Convert.ToInt16(text, CultureInfo.InvariantCulture);
                case "UInt16": return Convert.ToUInt16(text, CultureInfo.InvariantCulture);
                case "Int8": return Convert.ToSByte(text, CultureInfo.InvariantCulture);
                case "UInt8": return Convert.ToByte(text, CultureInfo.InvariantCulture);
                case "Float32": return Convert.ToSingle(text, CultureInfo.InvariantCulture);
                case "Float64": return Convert.ToDouble(text, CultureInfo.InvariantCulture);
                case "Boolean": return Convert.ToBoolean(text, CultureInfo.InvariantCulture);
                case "CString":
                case "String": return text;
                default:
                    throw new InvalidOperationException("UNSUPPORTED_BOXED_TYPE: " + boxedType);
            }
        }

        internal static object BuildFromToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return new BoxedValueRef();

            if (!(token is JObject obj))
                throw new InvalidOperationException(
                    "BoxedValueRef expects an object like {\"boxed_type\":\"Int32\",\"value\":12}");

            string typeName = obj.Value<string>("boxed_type")
                ?? obj.Value<string>("type")
                ?? obj.Value<string>("Type");
            if (string.IsNullOrEmpty(typeName))
                throw new InvalidOperationException("BoxedValueRef requires boxed_type");

            JToken valTok = obj["value"] ?? obj["Value"];
            bool hasValue = valTok != null && valTok.Type != JTokenType.Null;

            // An empty box must stay Inherited/null; Type=<scalar> with a null
            // payload is the shape that NREs EbxWriter when the project saves.
            bool emptyType = string.Equals(typeName, "Inherited", StringComparison.OrdinalIgnoreCase)
                || string.Equals(typeName, "Null", StringComparison.OrdinalIgnoreCase);
            if (emptyType)
            {
                if (hasValue)
                    throw new InvalidOperationException(
                        "BoxedValueRef type Inherited/Null cannot carry a value");
                return new BoxedValueRef();
            }
            if (!hasValue)
                throw new InvalidOperationException(
                    "BoxedValueRef requires value for boxed_type " + typeName);

            string text = valTok.Type == JTokenType.String ? valTok.Value<string>() : valTok.ToString();
            object value = ConvertScalar(text, typeName);

            EbxFieldType type = (EbxFieldType)Enum.Parse(typeof(EbxFieldType), typeName, true);
            string subName = obj.Value<string>("array_type") ?? obj.Value<string>("ArrayType");
            if (!string.IsNullOrEmpty(subName) &&
                !string.Equals(subName, "Inherited", StringComparison.OrdinalIgnoreCase))
            {
                EbxFieldType sub = (EbxFieldType)Enum.Parse(typeof(EbxFieldType), subName, true);
                return new BoxedValueRef(value, type, sub);
            }
            return new BoxedValueRef(value, type);
        }

        // "TypeRef 'Float32'" / "int32" / "Int32" -> "Int32"
        internal static string NormalizeTypeName(string valueType)
        {
            if (string.IsNullOrWhiteSpace(valueType))
                return "";
            string s = valueType.Trim();
            int quote = s.IndexOf('\'');
            if (quote >= 0)
            {
                int end = s.LastIndexOf('\'');
                if (end > quote)
                    s = s.Substring(quote + 1, end - quote - 1);
            }
            s = s.Trim().Trim('\'', '"');
            foreach (string name in Enum.GetNames(typeof(EbxFieldType)))
            {
                if (string.Equals(name, s, StringComparison.OrdinalIgnoreCase))
                    return name;
            }
            return s;
        }

        // The declared type of an interface field, from DataField.ValueType.TypeInfo.
        internal static string GetDeclaredTypeName(object fieldObj)
        {
            dynamic field = fieldObj;
            try
            {
                dynamic ti = field.ValueType?.TypeInfo;
                if (ti != null)
                    return NormalizeTypeName(ti.ToString());
            }
            catch { }
            return "";
        }

        // Write a scalar into a DataField's BoxedValue when the field already
        // carries a concrete boxed type. Returns false when the field has no
        // usable boxed slot (caller then falls back to DataField.Value).
        internal static bool TrySetScalarFromText(object fieldObj, string text)
        {
            dynamic field = fieldObj;
            dynamic bv = field.BoxedValue;
            string boxedType = bv == null ? "" : bv.Type.ToString();
            if (string.IsNullOrEmpty(boxedType) || boxedType == "Inherited" || boxedType == "Null")
            {
                // New fields start with an Inherited box; the declared ValueType
                // still tells us what the runtime expects.
                string declared = GetDeclaredTypeName(fieldObj);
                if (string.IsNullOrEmpty(declared))
                    return false;
                boxedType = declared;
            }

            if (boxedType == "Enum")
            {
                object current = bv?.Value;
                Type enumType = current?.GetType();
                if (enumType == null || !enumType.IsEnum)
                    enumType = TypeLibrary.GetType(GetDeclaredTypeName(fieldObj));
                if (enumType == null || !enumType.IsEnum)
                    throw new InvalidOperationException(
                        "UNSUPPORTED_BOXED_TYPE: Enum (cannot resolve the enum type)");
                field.BoxedValue = new BoxedValueRef(
                    Enum.Parse(enumType, text, true), EbxFieldType.Enum);
                return true;
            }

            if (boxedType == "Struct" || boxedType == "Array")
                throw new InvalidOperationException(
                    "UNSUPPORTED_BOXED_TYPE: " + boxedType + " (not supported by this tool yet)");

            // A declared ValueType can name an enum concrete type (ButtonEnum,
            // TeamId) rather than EbxFieldType.Enum; resolve it the same way.
            bool isEbxScalar = false;
            foreach (string name in Enum.GetNames(typeof(EbxFieldType)))
            {
                if (string.Equals(name, boxedType, StringComparison.OrdinalIgnoreCase))
                {
                    isEbxScalar = true;
                    break;
                }
            }
            if (!isEbxScalar)
            {
                Type declaredEnum = TypeLibrary.GetType(boxedType);
                if (declaredEnum != null && declaredEnum.IsEnum)
                {
                    field.BoxedValue = new BoxedValueRef(
                        Enum.Parse(declaredEnum, text, true), EbxFieldType.Enum);
                    return true;
                }
                throw new InvalidOperationException("UNSUPPORTED_BOXED_TYPE: " + boxedType);
            }

            object converted = ConvertScalar(text, boxedType);
            field.BoxedValue = new BoxedValueRef(converted,
                (EbxFieldType)Enum.Parse(typeof(EbxFieldType), boxedType, true));
            return true;
        }

        // The effective value of an interface field: DataField.Value when set,
        // otherwise the payload inside BoxedValueRef.
        internal static object ReadEffectiveValue(object fieldObj)
        {
            dynamic field = fieldObj;
            object value = null;
            try { value = (object)field.Value; } catch { }
            bool empty = value == null
                || (value is CString cs && string.IsNullOrEmpty((string)cs))
                || (value is string s && s.Length == 0);
            if (!empty)
                return value;
            try
            {
                dynamic bv = field.BoxedValue;
                if (bv != null && bv.Value != null)
                    return (object)bv.Value;
            }
            catch { }
            return value;
        }

        // Human-readable text for writers and diffs: type name plus payload.
        internal static string Format(BoxedValueRef bv)
        {
            if (bv == null)
                return "BoxedValueRef '(null)'";
            string text = bv.ToString();
            if (bv.Value == null)
                return text;
            return text + " value=" + FormatPayload(bv.Value);
        }

        internal static string FormatPayload(object value)
        {
            if (value == null)
                return "null";
            if (value is CString cs)
                return (string)cs;
            if (value is string s)
                return s;
            if (value is Enum)
                return value.ToString();
            if (value is PointerRef pr)
            {
                if (pr.Type == FrostySdk.IO.PointerRefType.External)
                    return "PointerRef(" + pr.External.FileGuid + "/" + pr.External.ClassGuid + ")";
                if (pr.Type == FrostySdk.IO.PointerRefType.Internal && pr.Internal != null)
                    return "PointerRef(" + pr.Internal.GetType().Name + ")";
                return "PointerRef(null)";
            }
            if (value is IList list)
            {
                var parts = new System.Collections.Generic.List<string>();
                int n = Math.Min(list.Count, 64);
                for (int i = 0; i < n; i++)
                    parts.Add(FormatPayload(list[i]));
                if (list.Count > n)
                    parts.Add("...");
                return "[" + list.Count + "]{" + string.Join(",", parts) + "}";
            }
            if (value is IFormattable fmt)
                return fmt.ToString(null, CultureInfo.InvariantCulture);

            // EBX structs are classes with public properties; a bare ToString()
            // is the type name only, which makes two different structs compare equal.
            Type t = value.GetType();
            if (t.IsClass && !t.IsPrimitive)
            {
                PropertyInfo[] props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                if (props.Length > 0)
                {
                    var parts = new System.Collections.Generic.List<string>();
                    foreach (PropertyInfo pi in props)
                    {
                        if (!pi.CanRead || pi.GetIndexParameters().Length != 0)
                            continue;
                        object pv;
                        try { pv = pi.GetValue(value); } catch { continue; }
                        parts.Add(pi.Name + "=" + FormatPayload(pv));
                    }
                    if (parts.Count > 0)
                        return t.Name + "{" + string.Join(",", parts) + "}";
                }
            }
            return value.ToString();
        }
    }
}
