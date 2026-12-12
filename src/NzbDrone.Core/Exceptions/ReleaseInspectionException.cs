using System;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Exceptions
{
    // A local inspection policy refused this release; the indexer itself may be healthy.
    public class ReleaseInspectionException : ReleaseDownloadException
    {
        public ReleaseInspectionException(ReleaseInfo release, string message)
            : base(release, message)
        {
        }

        public ReleaseInspectionException(ReleaseInfo release, string message, Exception innerException)
            : base(release, message, innerException)
        {
        }
    }
}
