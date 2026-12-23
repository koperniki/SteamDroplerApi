using System.Collections.Concurrent;
using SteamKit2;
using SteamKit2.Internal;

namespace SteamDroplerApi.Worker.Logic.SteamKitExtensions;

public sealed class InventoryWithErrorTracking : Inventory
{
    private const int MaxTrackedErrors = 512;
    private readonly ConcurrentDictionary<ulong, string> _errorMessages = new();

    public override void HandleResponseMsg(string methodName, PacketClientMsgProtobuf packetMsg)
    {
        var protoHeader = new ClientMsgProtobuf(packetMsg).ProtoHeader;
        var jobId = packetMsg.TargetJobID;
        var errorMessage = protoHeader.error_message;
        if (jobId != 0 && !string.IsNullOrEmpty(errorMessage))
        {
            if (_errorMessages.Count >= MaxTrackedErrors)
            {
                _errorMessages.Clear();
            }

            _errorMessages[jobId] = errorMessage;
        }

        base.HandleResponseMsg(methodName, packetMsg);
    }

    public string? TakeErrorMessage(JobID jobId)
    {
        return _errorMessages.TryRemove(jobId, out var message) ? message : null;
    }
}
