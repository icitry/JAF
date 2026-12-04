using System.Runtime.Serialization;

namespace JAF
{
    [DataContract]
    internal sealed class Settings
    {
        [DataMember]
        public string FileName = JAF.DesktopLink.LinkClient.DefaultFileName;
        [DataMember]
        public string Directory = "";
        [DataMember]
        public int NamingVersion = 2;
    }

    [DataContract]
    internal sealed class Session
    {
        [DataMember]
        public string AppId = AppStore.AppId;
        [DataMember]
        public int Pid;
        [DataMember]
        public long StartedUtcTicks;
        [DataMember]
        public string Executable;
        [DataMember]
        public string Mount;
        [DataMember]
        public string Log;
        [DataMember]
        public string State;
        [DataMember]
        public string DirectoryIdentity;
        [DataMember]
        public string MountTarget;
    }

    [DataContract]
    internal sealed class Status
    {
        [DataMember]
        public string Phase = "stopped";
        [DataMember]
        public string Message = "Ready.";
        [DataMember]
        public string Mount = "";
        [DataMember]
        public string FilePath = "";
        [DataMember]
        public string Log = "";
        [DataMember]
        public int HostPid;
        [DataMember]
        public bool Busy;
        [DataMember]
        public string LastCommand = "";
        [DataMember]
        public int ResetCount;
    }

    [DataContract]
    internal sealed class RuntimeStatus
    {
        [DataMember]
        public bool Compatible;
        [DataMember]
        public string Version = "";
        [DataMember]
        public string Dll = "";
        [DataMember]
        public string Message = "WinFsp runtime not found. Run the setup package; Windows may request administrator approval.";
    }

    [DataContract]
    internal class HostEvent
    {
        [DataMember(Name = "op")]
        public string Operation = "";
        [DataMember(Name = "path")]
        public string Path = "";
        [DataMember(Name = "message")]
        public string Message = "";
    }
}
