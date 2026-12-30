using Agora.Storage;
using static Agora.Execution.Sync.Wire;

namespace Agora.Execution.Sync;

public enum PeerAction { Pause, Resume, Remove, Reopen, Copy, Trash, Restore, Purge, Recover, Alternate, Keep }
