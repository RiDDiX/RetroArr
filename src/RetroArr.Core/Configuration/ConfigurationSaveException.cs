using System;
using System.IO;

namespace RetroArr.Core.Configuration
{
    // A settings file that could not be written; the message is fit for the user
    public class ConfigurationSaveException : IOException
    {
        public ConfigurationSaveException(string message, Exception inner) : base(message, inner) { }
    }
}
