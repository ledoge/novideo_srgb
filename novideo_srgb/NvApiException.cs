using System;

namespace novideo_srgb
{
    public class NvApiException : Exception
    {
        public const int NotSupported = -104;
        public const int InvalidConfiguration = -180;

        public int ErrorCode { get; }

        public NvApiException(string message, int errorCode) : base(message)
        {
            ErrorCode = errorCode;
        }

        public bool IsPermanent => ErrorCode == NotSupported;

        public bool IsTransientConfiguration => ErrorCode == InvalidConfiguration;
    }
}
