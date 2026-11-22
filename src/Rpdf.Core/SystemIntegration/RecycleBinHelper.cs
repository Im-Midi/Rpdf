using Microsoft.VisualBasic.FileIO;

namespace Rpdf.Core.SystemIntegration;

public static class RecycleBinHelper
{
    public static void MoveToRecycleBin(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("文件路径不能为空。", nameof(filePath));
        if (!File.Exists(filePath))
            throw new FileNotFoundException("找不到要删除的文件。", filePath);

        FileSystem.DeleteFile(
            filePath,
            UIOption.OnlyErrorDialogs,
            RecycleOption.SendToRecycleBin,
            UICancelOption.ThrowException);
    }
}
