using System.Text;
namespace MinGo.Agents.Core;

public sealed record AgentAttachment(string Name, string MediaType, string Data)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string DataUrl => $"data:{MediaType};base64,{Data}";
    public static AgentAttachment FromBytes(string name, byte[] bytes)
    {
        if (bytes.Length is 0 or > 5 * 1024 * 1024 || string.IsNullOrWhiteSpace(name) || name.Length > 180)
            throw new ArgumentException("附件名称或大小无效，单文件最多 5 MB。");
        var span = bytes.AsSpan();
        var type = span.StartsWith(new byte[] {137,80,78,71,13,10,26,10}) ? "image/png" :
            span.StartsWith(new byte[] {255,216,255}) ? "image/jpeg" :
            span.StartsWith("GIF87a"u8) || span.StartsWith("GIF89a"u8) ? "image/gif" :
            bytes.Length >= 12 && span[..4].SequenceEqual("RIFF"u8) && span.Slice(8,4).SequenceEqual("WEBP"u8) ? "image/webp" :
            span.StartsWith("%PDF-"u8) ? "application/pdf" : "text/plain";
        if (type == "text/plain")
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t' or '\uFEFF')))
                throw new ArgumentException("仅支持图片、PDF 或 UTF-8 文本。");
        }
        return new(Path.GetFileName(name), type, Convert.ToBase64String(bytes));
    }
    public static void Validate(IReadOnlyList<AgentAttachment> attachments, IReadOnlyList<string> modalities)
    {
        if (attachments.Count > 10) throw new ArgumentException("每条消息最多 10 个附件。");
        long total = 0;
        foreach (var item in attachments)
        {
            var bytes = Convert.FromBase64String(item.Data);
            if (FromBytes(item.Name, bytes).MediaType != item.MediaType) throw new ArgumentException("附件类型不匹配。");
            total += bytes.Length;
            var modality = item.MediaType.StartsWith("image/") ? "image" : item.MediaType == "application/pdf" ? "file" : "text";
            if (modality != "text" && !modalities.Contains(modality) && !modalities.Contains(item.MediaType) &&
                !(modality == "file" && modalities.Contains("pdf"))) throw new ArgumentException("当前模型协议未声明支持所选附件类型。");
        }
        if (total > 10 * 1024 * 1024) throw new ArgumentException("每条消息附件合计最多 10 MB。");
    }
}
