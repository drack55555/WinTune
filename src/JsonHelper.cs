using System;
using System.Text;
using System.Web.Script.Serialization;

namespace WinTune
{
    public static class JsonHelper
    {
        public static string Serialize<T>(T obj)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = int.MaxValue;
            string raw = serializer.Serialize(obj);
            return PrettyPrint(raw);
        }

        public static T Deserialize<T>(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return default(T);
            }

            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = int.MaxValue;
            return serializer.Deserialize<T>(json);
        }

        private static string PrettyPrint(string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                return string.Empty;
            }

            StringBuilder sb = new StringBuilder(json.Length * 2);
            int indent = 0;
            bool inString = false;
            bool escaped = false;
            int len = json.Length;

            for (int i = 0; i < len; i++)
            {
                char ch = json[i];

                if (inString)
                {
                    sb.Append(ch);
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        escaped = true;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    continue;
                }

                switch (ch)
                {
                    case '"':
                        inString = true;
                        sb.Append(ch);
                        break;

                    case '{':
                    case '[':
                        sb.Append(ch);
                        char nextNonWs = PeekNextNonWhitespace(json, i + 1);
                        if ((ch == '{' && nextNonWs == '}') || (ch == '[' && nextNonWs == ']'))
                        {
                            i = SkipWhitespaceIndex(json, i + 1);
                            sb.Append(json[i]);
                        }
                        else
                        {
                            sb.Append(Environment.NewLine);
                            indent++;
                            AppendIndent(sb, indent);
                        }
                        break;

                    case '}':
                    case ']':
                        sb.Append(Environment.NewLine);
                        if (indent > 0)
                        {
                            indent--;
                        }
                        AppendIndent(sb, indent);
                        sb.Append(ch);
                        break;

                    case ',':
                        sb.Append(ch);
                        sb.Append(Environment.NewLine);
                        AppendIndent(sb, indent);
                        break;

                    case ':':
                        sb.Append(": ");
                        break;

                    default:
                        sb.Append(ch);
                        break;
                }
            }

            return sb.ToString();
        }

        private static char PeekNextNonWhitespace(string s, int startIndex)
        {
            for (int i = startIndex; i < s.Length; i++)
            {
                if (!char.IsWhiteSpace(s[i]))
                {
                    return s[i];
                }
            }
            return '\0';
        }

        private static int SkipWhitespaceIndex(string s, int startIndex)
        {
            for (int i = startIndex; i < s.Length; i++)
            {
                if (!char.IsWhiteSpace(s[i]))
                {
                    return i;
                }
            }
            return s.Length - 1;
        }

        private static void AppendIndent(StringBuilder sb, int indent)
        {
            for (int i = 0; i < indent; i++)
            {
                sb.Append("  ");
            }
        }
    }
}
