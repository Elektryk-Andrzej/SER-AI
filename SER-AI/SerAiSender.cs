using CommandSystem;

namespace SER_AI;

public class SerAiSender : ICommandSender
{
    public void Respond(string message, bool success = true)
    {
    }

    public string LogName => "SER-AI";
}