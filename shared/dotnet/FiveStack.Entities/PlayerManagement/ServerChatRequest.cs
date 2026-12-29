namespace FiveStack.Entities.PlayerManagement;

public class ServerChatRequest
{
    public List<ServerChatLine> lines { get; set; } = new();
}

public class ServerChatLine
{
    public string steam_id { get; set; } = "";
    public string name { get; set; } = "";
    public bool team { get; set; }
    public string message { get; set; } = "";

    // Unix milliseconds: what tells a line sent again from the same words twice.
    public long at { get; set; }
}
