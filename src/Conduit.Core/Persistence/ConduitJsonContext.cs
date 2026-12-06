using System.Text.Json.Serialization;
using Conduit.Core.Models;

namespace Conduit.Core.Persistence;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ConduitSettings))]
[JsonSerializable(typeof(DownloadStateFile))]
[JsonSerializable(typeof(DownloadCatalogFile))]
internal sealed partial class ConduitJsonContext : JsonSerializerContext;
