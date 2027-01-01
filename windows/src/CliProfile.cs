using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Web.Script.Serialization;

namespace UsageMonitor
{
    static class CliProfile
    {
        const int MaxJsonBytes = 1024 * 1024;

        public static void Create(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (Directory.Exists(path)) throw new IOException("cli profile already exists");
            var access = new DirectorySecurity();
            access.SetAccessRuleProtection(true, false);
            using (var user = WindowsIdentity.GetCurrent()) Allow(access, user.User);
            Allow(access, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            Allow(access, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            Directory.CreateDirectory(path, access);
            RequirePrivate(path);
        }

        public static void RequirePrivate(string path)
        {
            var expected = new HashSet<SecurityIdentifier>
            {
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            };
            using (var user = WindowsIdentity.GetCurrent()) expected.Add(user.User);
            var access = Directory.GetAccessControl(path, AccessControlSections.Access);
            if (!access.AreAccessRulesProtected) throw new UnauthorizedAccessException("cli profile inherits access rules");
            foreach (FileSystemAccessRule rule in access.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (!expected.Remove((SecurityIdentifier)rule.IdentityReference)
                    || rule.AccessControlType != AccessControlType.Allow || rule.FileSystemRights != FileSystemRights.FullControl
                    || rule.InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)
                    || rule.PropagationFlags != PropagationFlags.None)
                    throw new UnauthorizedAccessException("unexpected cli profile access rule");
            }
            if (expected.Count != 0) throw new UnauthorizedAccessException("missing cli profile access rule");
        }

        static void Allow(DirectorySecurity access, SecurityIdentifier principal)
        {
            access.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        public static object ReadJson(string folder, string filename)
        {
            string path = AccountPaths.Child(folder, filename);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read))
            using (var reader = new StreamReader(stream))
            {
                if (stream.Length > MaxJsonBytes) throw new IOException("cli profile file too large");
                return new JavaScriptSerializer { MaxJsonLength = MaxJsonBytes }.DeserializeObject(reader.ReadToEnd());
            }
        }
    }
}
