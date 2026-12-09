using System.Text;
using MinGo.Agents.Core;
namespace MinGo.Agents.Providers;
internal static class AttachmentWire
{
    internal static List<object> Encode(AgentMessage message, string protocol)
    {
        var parts = new List<object>();
        void Text(string text) => parts.Add(protocol switch {
            "responses" => new { type = "input_text", text }, "generate-content" => new { text }, _ => new { type = "text", text } });
        if (message.Text.Length > 0) Text(message.Text);
        foreach (var attachment in message.Attachments)
        {
            if (attachment.MediaType == "text/plain") { Text($"文件：{attachment.Name}\n{Encoding.UTF8.GetString(Convert.FromBase64String(attachment.Data))}"); continue; }
            var image = attachment.MediaType.StartsWith("image/");
            parts.Add(protocol switch {
                "responses" when image => new { type = "input_image", image_url = attachment.DataUrl },
                "responses" => new { type = "input_file", filename = attachment.Name, file_data = attachment.DataUrl },
                "messages" => new { type = image ? "image" : "document", source = new { type = "base64", media_type = attachment.MediaType, data = attachment.Data } },
                "generate-content" => new { inlineData = new { mimeType = attachment.MediaType, data = attachment.Data } },
                _ when image => new { type = "image_url", image_url = new { url = attachment.DataUrl } },
                _ => new { type = "file", file = new { filename = attachment.Name, file_data = attachment.DataUrl } }
            });
        }
        return parts;
    }
}
