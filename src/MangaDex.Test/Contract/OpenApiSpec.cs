/*
 * Loads the vendored MangaDex OpenAPI spec (the highest-versioned api/openapi-<version>.yaml)
 * for the contract tests, offline. The repo root is found by walking up from the test's
 * base directory to MangaDex.sln, so no path is hard-coded.
 *
 * YamlDotNet deserializes into plain IDictionary<object, object> / IList<object> / string
 * trees; the helpers below read those and resolve local "#/components/..." references.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YamlDotNet.Serialization;

namespace MangaDex.Test.Contract
{
    internal sealed class OpenApiSpec
    {
        private static readonly Lazy<OpenApiSpec> Current = new Lazy<OpenApiSpec>(Load);

        public static OpenApiSpec Instance => Current.Value;

        public string FileName { get; }

        public IDictionary<object, object> Root { get; }

        private OpenApiSpec(string fileName, IDictionary<object, object> root)
        {
            FileName = fileName;
            Root = root;
        }

        public IDictionary<object, object> Paths => Map(Root, "paths");

        public IDictionary<object, object> Schemas => Map(Map(Root, "components"), "schemas");

        /// <summary>Follows a local $ref ("#/components/schemas/X") until a non-reference node.</summary>
        public IDictionary<object, object> Resolve(IDictionary<object, object> node)
        {
            var guard = 0;
            while (node != null && Str(node, "$ref") is string reference)
            {
                if (!reference.StartsWith("#/", StringComparison.Ordinal) || ++guard > 32)
                {
                    throw new InvalidOperationException("Unsupported $ref: " + reference);
                }
                object current = Root;
                foreach (var part in reference.Substring(2).Split('/'))
                {
                    current = (current as IDictionary<object, object>)?[part];
                }
                node = current as IDictionary<object, object>;
            }
            return node;
        }

        /// <summary>The schema name a $ref points at, or null when the node is not a schema reference.</summary>
        public static string RefName(IDictionary<object, object> node)
        {
            var reference = Str(node, "$ref");
            const string prefix = "#/components/schemas/";
            return reference != null && reference.StartsWith(prefix, StringComparison.Ordinal)
                ? reference.Substring(prefix.Length)
                : null;
        }

        /// <summary>Every property of a schema, merging allOf parts (later parts win).</summary>
        public IDictionary<string, IDictionary<object, object>> Properties(IDictionary<object, object> schema)
        {
            var result = new Dictionary<string, IDictionary<object, object>>(StringComparer.Ordinal);
            schema = Resolve(schema);
            if (schema == null)
            {
                return result;
            }
            foreach (var part in List(schema, "allOf"))
            {
                foreach (var pair in Properties(part as IDictionary<object, object>))
                {
                    result[pair.Key] = pair.Value;
                }
            }
            var properties = Map(schema, "properties");
            if (properties != null)
            {
                foreach (var pair in properties)
                {
                    result[(string)pair.Key] = pair.Value as IDictionary<object, object> ?? new Dictionary<object, object>();
                }
            }
            return result;
        }

        /// <summary>True when the schema describes an object with named properties (directly or via allOf).</summary>
        public bool HasProperties(IDictionary<object, object> schema) => Properties(schema).Count > 0;

        /// <summary>The schema's JSON type ("string", "integer", "number", "boolean", "array", "object"), or null.</summary>
        public string TypeOf(IDictionary<object, object> schema)
        {
            schema = Resolve(schema);
            if (schema == null)
            {
                return null;
            }
            var type = Str(schema, "type");
            if (type != null)
            {
                return type;
            }
            return Map(schema, "properties") != null || List(schema, "allOf").Count > 0 ? "object" : null;
        }

        /// <summary>The enum values of a schema, or null when it has none.</summary>
        public IList<string> EnumOf(IDictionary<object, object> schema)
        {
            schema = Resolve(schema);
            var values = schema == null ? null : schema.TryGetValue("enum", out var raw) ? raw as IList<object> : null;
            return values?.Select(v => v?.ToString()).ToList();
        }

        public static IDictionary<object, object> Map(IDictionary<object, object> node, string key) =>
            node != null && node.TryGetValue(key, out var value) ? value as IDictionary<object, object> : null;

        public static IList<object> List(IDictionary<object, object> node, string key) =>
            node != null && node.TryGetValue(key, out var value) && value is IList<object> list ? list : new List<object>();

        public static string Str(IDictionary<object, object> node, string key) =>
            node != null && node.TryGetValue(key, out var value) ? value as string : null;

        private static OpenApiSpec Load()
        {
            var root = FindRepoRoot();
            var spec = Directory.GetFiles(Path.Combine(root, "api"), "openapi-*.yaml")
                .Select(f => new { File = f, Version = ParseVersion(f) })
                .Where(f => f.Version != null)
                .OrderByDescending(f => f.Version)
                .Select(f => f.File)
                .FirstOrDefault()
                ?? throw new InvalidOperationException("No api/openapi-<version>.yaml under " + root);

            var yaml = new DeserializerBuilder().Build().Deserialize<object>(File.ReadAllText(spec));
            return new OpenApiSpec(Path.GetFileName(spec), (IDictionary<object, object>)yaml);
        }

        private static Version ParseVersion(string file)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            return Version.TryParse(name.Substring("openapi-".Length), out var version) ? version : null;
        }

        private static string FindRepoRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "MangaDex.sln")))
                {
                    return dir.FullName;
                }
            }
            throw new InvalidOperationException("MangaDex.sln not found above " + AppContext.BaseDirectory);
        }
    }
}
