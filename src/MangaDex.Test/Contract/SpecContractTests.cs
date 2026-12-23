/*
 * Offline contract tests between the hand-maintained client and the vendored OpenAPI spec
 * (the highest-versioned api/openapi-<version>.yaml). They catch API drift the round-trip and
 * Refit slice tests cannot see, because those never read the spec:
 *   - every spec operation (method + path) has a Refit method in MangaDex.Api, and the reverse;
 *   - each operation's path and query parameters match the method's parameters by wire name
 *     (AliasAs, including the "name[]" array aliases and the deepObject "order" dictionaries);
 *   - every property of every components/schemas schema maps to a model property with the same
 *     [JsonPropertyName], and the reverse, with a coarse JSON-type check and the [EnumMember]
 *     values compared against the spec's enum lists.
 * Each test collects every mismatch and fails once with the whole list.
 *
 * Deliberate gaps go into the allow-lists below, keyed by the exact mismatch text, each with
 * its reason. An allow-list entry that no longer matches anything fails the test too, so the
 * lists cannot rot.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using MangaDex.Model;
using Refit;
using Xunit;

namespace MangaDex.Test.Contract
{
    public class SpecContractTests
    {
        private static readonly string[] HttpMethods = { "get", "put", "post", "delete", "patch", "head", "options" };

        private static readonly Assembly Library = typeof(Response).Assembly;

        // ---- allow-lists: exact mismatch text -> why it is deliberate ----------------------------

        private static readonly Dictionary<string, string> AllowedOperationGaps = new Dictionary<string, string>
        {
        };

        private static readonly Dictionary<string, string> AllowedParameterGaps = new Dictionary<string, string>
        {
            // The spec marks these four id arrays "style: deepObject", which OpenAPI does not define
            // for arrays, so it does not say how they are sent; the client sends them CollectionFormat.Csv
            // (one "name=a,b" pair) instead of the Multi ("name=a&name=b") used for every other array.
            // Left as they are until the wire format is confirmed: changing it changes what is sent.
            ["GET /rating (IRatingApi.GetRating): array 'manga' needs [Query(CollectionFormat.Multi)]"] = "deepObject array, wire format unconfirmed",
            ["GET /statistics/chapter (IStatisticsApi.GetStatisticsChapters): array 'chapter[]' needs [Query(CollectionFormat.Multi)]"] = "deepObject array, wire format unconfirmed",
            ["GET /statistics/group (IStatisticsApi.GetStatisticsGroups): array 'group[]' needs [Query(CollectionFormat.Multi)]"] = "deepObject array, wire format unconfirmed",
            ["GET /statistics/manga (IStatisticsApi.GetStatisticsManga): array 'manga[]' needs [Query(CollectionFormat.Multi)]"] = "deepObject array, wire format unconfirmed",
        };

        private static readonly Dictionary<string, string> AllowedPropertyGaps = new Dictionary<string, string>
        {
            // Orphan account schemas: no operation in the spec references them (the account
            // create/activate/recover endpoints are gone from the paths), so there is nothing to model.
            ["AccountActivateResponse: in the spec, no model class"] = "orphan schema, referenced by no operation",
            ["CreateAccount: in the spec, no model class"] = "orphan schema, referenced by no operation",
            ["RecoverCompleteBody: in the spec, no model class"] = "orphan schema, referenced by no operation",
            ["SendAccountActivationCode: in the spec, no model class"] = "orphan schema, referenced by no operation",
        };

        private static readonly Dictionary<string, string> AllowedTypeGaps = new Dictionary<string, string>
        {
        };

        // ---- operations ----------------------------------------------------------------------

        [Fact]
        public void Every_Spec_Operation_Has_A_Refit_Method_And_The_Reverse()
        {
            var spec = SpecOperations();
            var code = CodeOperations();
            var problems = new List<string>();

            foreach (var key in spec.Keys.Where(k => !code.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal))
            {
                problems.Add($"{spec[key].Display}: in the spec, no Refit method");
            }
            foreach (var key in code.Keys.Where(k => !spec.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal))
            {
                foreach (var method in code[key])
                {
                    problems.Add($"{key}: {Describe(method)} has no operation in the spec");
                }
            }

            Report("operations", problems, AllowedOperationGaps);
        }

        // ---- parameters ----------------------------------------------------------------------

        [Fact]
        public void Operation_Parameters_Match_By_Wire_Name()
        {
            var spec = SpecOperations();
            var code = CodeOperations();
            var problems = new List<string>();

            foreach (var key in spec.Keys.Where(code.ContainsKey).OrderBy(k => k, StringComparer.Ordinal))
            {
                var operation = spec[key];
                foreach (var method in code[key])
                {
                    CompareParameters(operation, method, problems);
                }
            }

            Report("parameters", problems, AllowedParameterGaps);
        }

        private static void CompareParameters(SpecOperation operation, MethodInfo method, List<string> problems)
        {
            var where = $"{operation.Display} ({Describe(method)})";
            var refitPath = StripQuery(method.GetCustomAttribute<HttpMethodAttribute>().Path);
            var codePlaceholders = Placeholders(refitPath);
            var codeQuery = new Dictionary<string, ParameterInfo>(StringComparer.Ordinal);
            var boundPlaceholders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var multipart = method.GetCustomAttribute<MultipartAttribute>() != null;
            var codeForm = new List<string>();

            foreach (var parameter in method.GetParameters())
            {
                if (parameter.ParameterType == typeof(CancellationToken)
                    || parameter.GetCustomAttribute<BodyAttribute>() != null
                    || parameter.GetCustomAttribute<HeaderAttribute>() != null
                    || parameter.GetCustomAttribute<HeaderCollectionAttribute>() != null
                    || parameter.GetCustomAttribute<AuthorizeAttribute>() != null
                    || parameter.GetCustomAttribute<PropertyAttribute>() != null)
                {
                    continue;
                }
                var wire = WireName(parameter);
                if (codePlaceholders.Contains(wire, StringComparer.OrdinalIgnoreCase))
                {
                    boundPlaceholders.Add(wire);
                }
                else if (multipart)
                {
                    codeForm.Add(wire);
                }
                else
                {
                    codeQuery[wire] = parameter;
                }
            }

            // a [Multipart] method sends its other parameters as form parts of the request body
            if (multipart || operation.FormFields.Count > 0)
            {
                foreach (var field in operation.FormFields.Where(f => !codeForm.Contains(f)))
                {
                    problems.Add($"{where}: multipart field '{field}' is missing");
                }
                foreach (var field in codeForm.Where(f => !operation.FormFields.Contains(f)))
                {
                    problems.Add($"{where}: multipart field '{field}' is not in the spec");
                }
            }

            foreach (var placeholder in codePlaceholders.Where(p => !boundPlaceholders.Contains(p)))
            {
                problems.Add($"{where}: path placeholder {{{placeholder}}} is bound to no parameter");
            }

            var specPath = operation.PathParameters;
            if (!specPath.SequenceEqual(codePlaceholders, StringComparer.Ordinal))
            {
                problems.Add($"{where}: path parameters are {{{string.Join("}, {", codePlaceholders)}}}, the spec has {{{string.Join("}, {", specPath)}}}");
            }

            foreach (var pair in operation.QueryParameters.Where(p => !codeQuery.ContainsKey(p.Key)))
            {
                problems.Add($"{where}: query parameter '{pair.Key}' is missing");
            }
            foreach (var wire in codeQuery.Keys.Where(k => !operation.QueryParameters.ContainsKey(k)))
            {
                problems.Add($"{where}: query parameter '{wire}' is not in the spec");
            }

            foreach (var pair in operation.QueryParameters.Where(p => codeQuery.ContainsKey(p.Key)))
            {
                var parameter = codeQuery[pair.Key];
                var specParameter = pair.Value;
                var type = parameter.ParameterType;
                var specType = OpenApiSpec.Instance.TypeOf(OpenApiSpec.Map(specParameter, "schema"));
                // deepObject objects (the "order" maps) are dictionaries whose keys the caller writes as
                // "order[field]"; the spec also marks a few arrays deepObject, which stay Multi lists
                if (OpenApiSpec.Str(specParameter, "style") == "deepObject" && specType == "object")
                {
                    if (!typeof(IDictionary<string, string>).IsAssignableFrom(type))
                    {
                        problems.Add($"{where}: deepObject '{pair.Key}' should be an IDictionary<string, string>, is {Name(type)}");
                    }
                    continue;
                }
                if (specType == "array" && IsCollection(type))
                {
                    var query = parameter.GetCustomAttribute<QueryAttribute>();
                    if (query == null || query.CollectionFormat != CollectionFormat.Multi)
                    {
                        problems.Add($"{where}: array '{pair.Key}' needs [Query(CollectionFormat.Multi)]");
                    }
                }
            }
        }

        // ---- schemas -------------------------------------------------------------------------

        [Fact]
        public void Every_Schema_Property_Maps_To_A_Model_Property_And_The_Reverse()
        {
            var problems = new List<string>();
            foreach (var pair in ObjectSchemas())
            {
                var model = Library.GetType("MangaDex.Model." + pair.Key);
                if (model == null)
                {
                    problems.Add($"{pair.Key}: in the spec, no model class");
                    continue;
                }
                CompareProperties(pair.Key, pair.Value, model, problems, typeAndEnumChecks: false);
            }
            Report("schema properties", problems, AllowedPropertyGaps);
        }

        [Fact]
        public void Schema_Property_Types_And_Enums_Match_The_Models()
        {
            var problems = new List<string>();
            foreach (var pair in ObjectSchemas())
            {
                var model = Library.GetType("MangaDex.Model." + pair.Key);
                if (model != null)
                {
                    CompareProperties(pair.Key, pair.Value, model, problems, typeAndEnumChecks: true);
                }
            }
            Report("schema types and enums", problems, AllowedTypeGaps);
        }

        private static IEnumerable<KeyValuePair<string, IDictionary<object, object>>> ObjectSchemas()
        {
            var spec = OpenApiSpec.Instance;
            foreach (var pair in spec.Schemas.OrderBy(p => (string)p.Key, StringComparer.Ordinal))
            {
                var schema = pair.Value as IDictionary<object, object>;
                if (spec.HasProperties(schema))
                {
                    yield return new KeyValuePair<string, IDictionary<object, object>>((string)pair.Key, schema);
                }
            }
        }

        private static void CompareProperties(string where, IDictionary<object, object> schema, Type model,
            List<string> problems, bool typeAndEnumChecks)
        {
            var spec = OpenApiSpec.Instance;
            var specProperties = spec.Properties(schema);
            var codeProperties = JsonProperties(model);

            foreach (var name in specProperties.Keys.Where(k => !codeProperties.ContainsKey(k)))
            {
                if (!typeAndEnumChecks)
                {
                    problems.Add($"{where}.{name}: in the spec, not on {model.Name}");
                }
            }
            foreach (var name in codeProperties.Keys.Where(k => !specProperties.ContainsKey(k)))
            {
                if (!typeAndEnumChecks)
                {
                    problems.Add($"{where}.{name}: on {model.Name}, not in the spec");
                }
            }

            foreach (var name in specProperties.Keys.Where(codeProperties.ContainsKey))
            {
                var propertySchema = specProperties[name];
                var property = codeProperties[name];
                var path = $"{where}.{name}";
                if (typeAndEnumChecks)
                {
                    CompareType(path, propertySchema, property.PropertyType, problems);
                }
                RecurseIntoInlineObjects(path, propertySchema, property.PropertyType, problems, typeAndEnumChecks);
            }
        }

        /// <summary>
        /// Inline (non-$ref) object schemas become nested model classes (LoginResponse.token ->
        /// LoginResponseToken); check those too, as well as inline array items and map values.
        /// </summary>
        private static void RecurseIntoInlineObjects(string path, IDictionary<object, object> schema, Type type,
            List<string> problems, bool typeAndEnumChecks)
        {
            var spec = OpenApiSpec.Instance;
            if (schema == null || OpenApiSpec.RefName(schema) != null)
            {
                return;
            }
            var clr = Unwrap(type);
            var specType = spec.TypeOf(schema);
            if (specType == "object" && spec.HasProperties(schema) && IsModel(clr))
            {
                CompareProperties(path, schema, clr, problems, typeAndEnumChecks);
            }
            else if (specType == "array" && IsCollection(clr))
            {
                RecurseIntoInlineObjects(path + "[]", OpenApiSpec.Map(schema, "items"), ElementType(clr), problems, typeAndEnumChecks);
            }
            else if (specType == "object" && OpenApiSpec.Map(schema, "additionalProperties") is IDictionary<object, object> values
                     && DictionaryValueType(clr) is Type valueType)
            {
                RecurseIntoInlineObjects(path + "{}", values, valueType, problems, typeAndEnumChecks);
            }
        }

        private static void CompareType(string path, IDictionary<object, object> schema, Type type, List<string> problems)
        {
            var spec = OpenApiSpec.Instance;
            var specType = spec.TypeOf(schema);
            var clr = Unwrap(type);
            var codeType = JsonKind(clr);
            if (specType != null && codeType != "any" && specType != codeType)
            {
                problems.Add($"{path}: spec type {specType}, model has {Name(type)} ({codeType})");
                return;
            }

            // enum lists: on the value itself, or on the items of an array
            var enumSchema = schema;
            var enumType = clr;
            if (specType == "array" && IsCollection(clr))
            {
                enumSchema = OpenApiSpec.Map(spec.Resolve(schema), "items");
                enumType = Unwrap(ElementType(clr));
            }
            var specValues = spec.EnumOf(enumSchema);
            if (specValues == null || enumType == null || !enumType.IsEnum)
            {
                return;
            }
            var codeValues = EnumMemberValues(enumType);
            foreach (var value in specValues.Where(v => !codeValues.Contains(v)))
            {
                problems.Add($"{path}: enum value '{value}' missing from {Name(enumType)}");
            }
            foreach (var value in codeValues.Where(v => !specValues.Contains(v)))
            {
                problems.Add($"{path}: {Name(enumType)} has '{value}', not in the spec");
            }
        }

        // ---- spec side -----------------------------------------------------------------------

        private sealed class SpecOperation
        {
            public string Display;
            public List<string> PathParameters;
            public Dictionary<string, IDictionary<object, object>> QueryParameters;
            public List<string> FormFields;
        }

        private static Dictionary<string, SpecOperation> SpecOperations()
        {
            var spec = OpenApiSpec.Instance;
            var result = new Dictionary<string, SpecOperation>(StringComparer.Ordinal);
            foreach (var pathPair in spec.Paths)
            {
                var path = (string)pathPair.Key;
                var item = (IDictionary<object, object>)pathPair.Value;
                foreach (var verb in HttpMethods)
                {
                    var operation = OpenApiSpec.Map(item, verb);
                    if (operation == null)
                    {
                        continue;
                    }
                    // operation-level parameters override path-level ones with the same name + location
                    var parameters = new Dictionary<string, IDictionary<object, object>>(StringComparer.Ordinal);
                    foreach (var raw in OpenApiSpec.List(item, "parameters").Concat(OpenApiSpec.List(operation, "parameters")))
                    {
                        var parameter = spec.Resolve(raw as IDictionary<object, object>);
                        parameters[OpenApiSpec.Str(parameter, "in") + ":" + OpenApiSpec.Str(parameter, "name")] = parameter;
                    }
                    var display = verb.ToUpperInvariant() + " " + path;
                    result[Key(verb, path)] = new SpecOperation
                    {
                        Display = display,
                        PathParameters = Placeholders(path),
                        QueryParameters = parameters.Values
                            .Where(p => OpenApiSpec.Str(p, "in") == "query")
                            .ToDictionary(p => OpenApiSpec.Str(p, "name"), p => p, StringComparer.Ordinal),
                        FormFields = spec.Properties(OpenApiSpec.Map(OpenApiSpec.Map(OpenApiSpec.Map(
                                OpenApiSpec.Map(operation, "requestBody"), "content"), "multipart/form-data"), "schema"))
                            .Keys.ToList(),
                    };
                }
            }
            return result;
        }

        // ---- code side -----------------------------------------------------------------------

        private static Dictionary<string, List<MethodInfo>> CodeOperations()
        {
            var result = new Dictionary<string, List<MethodInfo>>(StringComparer.Ordinal);
            var interfaces = Library.GetTypes().Where(t => t.IsInterface && t.Namespace == "MangaDex.Api");
            foreach (var method in interfaces.SelectMany(i => i.GetMethods()))
            {
                var http = method.GetCustomAttribute<HttpMethodAttribute>();
                if (http == null)
                {
                    continue;
                }
                var key = Key(http.Method.Method, StripQuery(http.Path));
                if (!result.TryGetValue(key, out var list))
                {
                    result[key] = list = new List<MethodInfo>();
                }
                list.Add(method);
            }
            return result;
        }

        private static string WireName(ParameterInfo parameter) =>
            parameter.GetCustomAttribute<AliasAsAttribute>()?.Name ?? parameter.Name;

        private static Dictionary<string, PropertyInfo> JsonProperties(Type model)
        {
            var result = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (var property in model.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetIndexParameters().Length > 0
                    || property.GetCustomAttribute<JsonExtensionDataAttribute>() != null
                    || property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition == JsonIgnoreCondition.Always)
                {
                    continue;
                }
                var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;
                result[name] = property;
            }
            return result;
        }

        private static HashSet<string> EnumMemberValues(Type enumType) =>
            new HashSet<string>(
                enumType.GetFields(BindingFlags.Public | BindingFlags.Static)
                    .Select(f => f.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? f.Name),
                StringComparer.Ordinal);

        // ---- type helpers ----------------------------------------------------------------------

        private static string JsonKind(Type type)
        {
            if (type == null || type == typeof(object))
            {
                return "any";
            }
            if (type == typeof(string) || type == typeof(Guid) || type == typeof(DateTime)
                || type == typeof(DateTimeOffset) || type == typeof(Uri) || type.IsEnum)
            {
                return "string";
            }
            if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte))
            {
                return "integer";
            }
            if (type == typeof(double) || type == typeof(float) || type == typeof(decimal))
            {
                return "number";
            }
            if (type == typeof(bool))
            {
                return "boolean";
            }
            if (DictionaryValueType(type) != null)
            {
                return "object";
            }
            if (IsCollection(type))
            {
                return "array";
            }
            return "object";
        }

        private static Type Unwrap(Type type) => type == null ? null : Nullable.GetUnderlyingType(type) ?? type;

        private static bool IsModel(Type type) => type != null && type.IsClass && type.Namespace == "MangaDex.Model";

        private static bool IsCollection(Type type) =>
            type != null && type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type) && DictionaryValueType(type) == null;

        private static Type ElementType(Type type)
        {
            if (type.IsArray)
            {
                return type.GetElementType();
            }
            var enumerable = new[] { type }.Concat(type.GetInterfaces())
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return enumerable?.GetGenericArguments()[0];
        }

        private static Type DictionaryValueType(Type type)
        {
            if (type == null)
            {
                return null;
            }
            var dictionary = new[] { type }.Concat(type.GetInterfaces())
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));
            return dictionary?.GetGenericArguments()[1];
        }

        private static string Name(Type type)
        {
            if (Nullable.GetUnderlyingType(type) is Type inner)
            {
                return Name(inner) + "?";
            }
            if (!type.IsGenericType)
            {
                return type.IsNested ? type.DeclaringType.Name + "." + type.Name : type.Name;
            }
            var name = type.Name.Substring(0, type.Name.IndexOf('`'));
            return name + "<" + string.Join(", ", type.GetGenericArguments().Select(Name)) + ">";
        }

        // ---- shared helpers --------------------------------------------------------------------

        private static string Key(string verb, string path) =>
            verb.ToUpperInvariant() + " " + Regex.Replace(path, @"\{[^}]*\}", "{}");

        private static string StripQuery(string path)
        {
            var query = path.IndexOf('?');
            return query < 0 ? path : path.Substring(0, query);
        }

        private static List<string> Placeholders(string path) =>
            Regex.Matches(path, @"\{\**([^}:]+)[^}]*\}").Cast<Match>().Select(m => m.Groups[1].Value).ToList();

        private static string Describe(MethodInfo method) => method.DeclaringType.Name + "." + method.Name;

        private static void Report(string what, List<string> problems, Dictionary<string, string> allowed)
        {
            var unexpected = problems.Where(p => !allowed.ContainsKey(p)).Distinct().ToList();
            var stale = allowed.Keys.Where(k => !problems.Contains(k)).ToList();
            var lines = new List<string>();
            if (unexpected.Count > 0)
            {
                lines.Add($"{unexpected.Count} {what} mismatch(es) against {OpenApiSpec.Instance.FileName}:");
                lines.AddRange(unexpected.Select(p => "  - " + p));
            }
            if (stale.Count > 0)
            {
                lines.Add($"{stale.Count} allow-list entr(y/ies) no longer match anything; remove them:");
                lines.AddRange(stale.Select(p => "  - " + p));
            }
            Assert.True(lines.Count == 0, string.Join(Environment.NewLine, lines));
        }
    }
}
