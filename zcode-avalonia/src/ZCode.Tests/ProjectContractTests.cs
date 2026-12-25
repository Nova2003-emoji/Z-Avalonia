using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Services;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// Regression guard for the Win11 M4.5 sidebar bug: `project.list` returns roots as objects and
/// timestamps as Unix milliseconds, so the old string[]/DateTimeOffset DTO threw `JsonException`
/// and the UI silently showed “未发现项目”.
/// </summary>
public sealed class ProjectContractTests
{
    private const string RealProjectListPayload = """
    {
      "projects": [
        {
          "id": "host-local-42",
          "hostId": "local",
          "name": "workspace",
          "nameOverridden": false,
          "position": 0,
          "pinned": false,
          "deleted": false,
          "createdAt": 1798024000000,
          "updatedAt": 1798024001234,
          "roots": [
            { "rootPath": "C:\\repo\\project", "position": 0, "isPrimary": true },
            { "rootPath": "C:\\repo\\shared", "position": 1, "isPrimary": false }
          ],
          "primaryRootStatus": "available"
        }
      ],
      "revision": 0
    }
    """;

    [Fact]
    public void Real_project_list_payload_deserializes_without_reflection()
    {
        var result = JsonSerializer.Deserialize(RealProjectListPayload, ZCodeJson.Info<ProjectListResult>());

        Assert.NotNull(result);
        var dto = Assert.Single(result!.Projects);
        Assert.Equal("host-local-42", dto.Id);
        Assert.Equal(2, dto.Roots.Length);
        Assert.Equal("C:\\repo\\project", dto.Roots[0].RootPath);
        Assert.True(dto.Roots[0].IsPrimary);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1798024001234), dto.UpdatedAt);
    }

    [Fact]
    public void Dto_mapping_keeps_ordered_roots_and_the_primary_root()
    {
        var result = JsonSerializer.Deserialize(RealProjectListPayload, ZCodeJson.Info<ProjectListResult>())!;
        var project = DtoMapping.ToProject(result.Projects[0]);

        Assert.Equal(["C:\\repo\\project", "C:\\repo\\shared"], project.Roots);
        Assert.Equal("C:\\repo\\project", project.PrimaryRoot);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1798024001234), project.UpdatedAt);
    }

    [Fact]
    public void Unix_milliseconds_converter_also_accepts_iso_strings()
    {
        const string json = """{"updatedAt":"2026-12-23T01:02:03Z","roots":[]}""";
        var dto = JsonSerializer.Deserialize(json, ZCodeJson.Info<ProjectDto>());

        Assert.NotNull(dto);
        Assert.Equal(
            DateTimeOffset.Parse("2026-12-23T01:02:03Z", System.Globalization.CultureInfo.InvariantCulture),
            dto!.UpdatedAt);
    }
}
