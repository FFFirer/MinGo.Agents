using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using MinGo.Agents.Skills;

internal static class SkillManagementApi
{
    private const int MaxUploadBytes = SkillDocument.MaxBytes + 16 * 1024;
    private sealed record StateEdit(bool? Enabled, string? Digest, string? Revision);

    internal static void MapSkillManagement(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            if (!SettingsAccess.Allowed(context.HttpContext)) return Error(403, "skill_management_forbidden");
            try { return await next(context); }
            catch (SkillManagementException error) { return Error(error.Status, error.Code); }
            catch (SkillDocumentException error) { return Error(DocumentStatus(error.Code), error.Code); }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            { return Error(500, "skill_storage_failed"); }
        });

        var application = api.MapGroup("/skills");
        application.MapGet("", (SkillSettings skills) => Results.Ok(skills.List((Guid?)null)));
        application.MapGet("/libraries", (SkillSettings skills) => Results.Ok(skills.Libraries(null, false)));
        application.MapPost("/refresh", (SkillSettings skills) => Results.Ok(skills.Libraries(null, true)));
        application.MapGet("/{id}", (string id, SkillSettings skills) => Results.Ok(skills.Get(null, id)));
        application.MapPost("", Import);
        application.MapPut("/{id}/state", (string id, HttpRequest request, SkillSettings skills, CancellationToken ct) =>
            SetState(null, id, request, skills, ct));
        application.MapDelete("/{id}", (string id, string? digest, SkillSettings skills) =>
        {
            skills.Remove(id, ReadDigest(digest));
            return Results.NoContent();
        });

        var project = api.MapGroup("/workspaces/{workspace:guid}/skills");
        project.MapGet("", (Guid workspace, SkillSettings skills) => Results.Ok(skills.List(workspace)));
        project.MapGet("/libraries", (Guid workspace, SkillSettings skills) => Results.Ok(skills.Libraries(workspace, false)));
        project.MapPost("/refresh", (Guid workspace, SkillSettings skills) => Results.Ok(skills.Libraries(workspace, true)));
        project.MapGet("/{id}", (Guid workspace, string id, SkillSettings skills) => Results.Ok(skills.Get(workspace, id)));
        project.MapPut("/{id}/state", (Guid workspace, string id, HttpRequest request, SkillSettings skills, CancellationToken ct) =>
            SetState(workspace, id, request, skills, ct));
    }

    private static async Task<IResult> Import(HttpRequest request, SkillSettings settings, CancellationToken ct)
    {
        if (!settings.Enabled) return Error(403, "skills_disabled");
        if (request.ContentLength > MaxUploadBytes) return Error(413, "skill_too_large");
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxUploadBytes;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            !media.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return Error(400, "skill_invalid_upload");
        var boundary = HeaderUtilities.RemoveQuotes(media.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 70) return Error(400, "skill_invalid_upload");
        var bytes = new byte[SkillDocument.MaxBytes + 1];
        int length;
        try
        {
            var reader = new MultipartReader(boundary, request.Body);
            var section = await reader.ReadNextSectionAsync(ct);
            if (section is null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                !disposition.IsFileDisposition() || HeaderUtilities.RemoveQuotes(disposition.Name).Value != "file")
                return Error(400, "skill_invalid_upload");
            length = await section.Body.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
            if (length > SkillDocument.MaxBytes) return Error(413, "skill_too_large");
            if (await reader.ReadNextSectionAsync(ct) is not null) return Error(400, "skill_invalid_upload");
        }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
        { return Error(413, "skill_too_large"); }
        catch (Exception error) when (error is IOException or InvalidDataException)
        { return Error(400, "skill_invalid_upload"); }
        ct.ThrowIfCancellationRequested();
        var imported = settings.Import(bytes.AsSpan(0, length));
        return Results.Created($"/api/skills/{Uri.EscapeDataString(imported.Id)}", imported);
    }

    private static async Task<IResult> SetState(Guid? workspace, string id, HttpRequest request, SkillSettings skills,
        CancellationToken ct)
    {
        StateEdit? edit;
        try { edit = await request.ReadFromJsonAsync<StateEdit>(ct); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        { return Error(400, "skill_invalid_state"); }
        if (edit?.Enabled is not { } enabled) return Error(400, "skill_invalid_state");
        return Results.Ok(skills.SetState(workspace, id, enabled, ReadDigest(edit.Digest), edit.Revision));
    }

    private static string ReadDigest(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit)
        ? digest.ToUpperInvariant() : throw new SkillManagementException(400, "skill_invalid_digest");

    private static int DocumentStatus(string code) => code switch
    {
        "skill_too_large" => 413,
        "skill_catalog_limit" => 422,
        "skill_unsafe_path" => 403,
        "skill_read_failed" => 500,
        _ => 400
    };

    private static IResult Error(int status, string code) => Results.Json(new
    {
        code,
        message = code switch
        {
            "skill_management_forbidden" => "当前请求无权管理技能。",
            "skills_disabled" => "服务已暂停技能选择和导入。",
            "skill_read_only" => "此技能由服务配置或项目文件管理。",
            "skill_not_found" => "未找到此技能或其工作区不可用。",
            "skill_name_conflict" => "应用库已有同名技能。",
            "skill_version_changed" => "技能内容已变化，请重新预览后再确认。",
            "skill_too_large" => "技能文件不能超过 128 KiB。",
            "skill_catalog_limit" => "每个技能目录最多支持 500 个候选项。",
            "skill_invalid_upload" => "请上传一个 SKILL.md 文件。",
            "skill_invalid_state" or "skill_invalid_digest" => "请提供操作状态及预览版本。",
            "skill_unsafe_path" => "技能目录或文件使用了链接。",
            "skill_read_failed" or "skill_storage_failed" => "技能存储暂时不可用，请重试。",
            _ => "技能文件格式无效，请检查 UTF-8 编码、YAML 头和正文。"
        }
    }, statusCode: status);
}
