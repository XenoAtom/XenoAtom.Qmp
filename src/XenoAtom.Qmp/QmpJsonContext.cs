// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace XenoAtom.Qmp;

/// <summary>
/// Source-generated <see cref="System.Text.Json"/> metadata context for NativeAOT-compatible QMP serialization.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.KebabCaseLower,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(QmpVersion))]
[JsonSerializable(typeof(QmpGreeting))]
[JsonSerializable(typeof(QmpVmStatus))]
[JsonSerializable(typeof(QmpCommandInfo))]
[JsonSerializable(typeof(List<QmpCommandInfo>))]
[JsonSerializable(typeof(QmpTimestamp))]
[JsonSerializable(typeof(QmpEvent))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class QmpJsonContext : JsonSerializerContext
{
}
