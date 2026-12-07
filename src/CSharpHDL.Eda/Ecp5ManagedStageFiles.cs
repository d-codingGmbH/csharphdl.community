using System.Text;

namespace CSharpHDL.Eda;

/// <summary>Selected macOS host file boundary; separate from pure preparation/verification.</summary>
public static class Ecp5ManagedStageFiles
{
    public static string ReadUtf8(string path,int cap)
    {
        if(cap is <1 or >Ecp5ManagedStages.MaxBundleBytes)throw new Ecp5ManagedException("HostInputLimit","/","Finite explicit file budget required.");
        return new UTF8Encoding(false,true).GetString(EdaJobFiles.Read(path,cap));
    }
    public static void RejectRedirect(string path)=>EdaJobFiles.RejectLinks(path);
}
