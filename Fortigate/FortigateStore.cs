// Copyright 2023 Keyfactor
// 
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
// 
//     http://www.apache.org/licenses/LICENSE-2.0
// 
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using System.Collections.Generic;

using Newtonsoft.Json;

using Keyfactor.Logging;

using Keyfactor.Extensions.Orchestrator.Fortigate.Api;

using System.Net.Http;
//using System.Net.Http.Json;

using System.Linq;
using System.Web;
using System.Text;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Asn1.Ocsp;

namespace Keyfactor.Extensions.Orchestrator.Fortigate
{
    public class FortigateStore
    {
        private ILogger logger { get; set; }
        private string FortigateHost { get; set; }
        private string VDOM { get; set; }

        private enum CertificateScope
        {
            vdom,
            global
        }

        private static readonly string available_certificates = "/api/v2/monitor/system/available-certificates";

        private static readonly string download_certificate = "/api/v2/monitor/system/certificate/download";

        private static readonly string import_certificate_api = "/api/v2/monitor/vpn-certificate/local/import";

        private static readonly string get_vdom_api = "/api/v2/cmdb/system/vdom/";

        private static readonly string delete_certificate_api = "/api/v2/cmdb/vpn.certificate/local/";

        private static readonly string cert_usage_api = "/api/v2/monitor/system/object/usage";

        private static readonly string https_usage_api = "/api/v2/cmdb/system/global";

        private readonly HttpClientHandler handler = new HttpClientHandler()
        {
            ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (httpRequestMessage, cert, certChain, policyErrors) => { return true; }
        };
        private readonly HttpClient client;

        public FortigateStore(string fortigateHost, string accessToken, string vdom)
        {
            logger = LogHandler.GetClassLogger(this.GetType());

            logger.MethodEntry(LogLevel.Debug);

            client = new HttpClient(handler);
            FortigateHost = fortigateHost;
            client.DefaultRequestHeaders.Add("Authorization", $"Bearer {accessToken}");
            VDOM = string.IsNullOrEmpty(vdom) ? "root" : vdom;

            if (GetVDOMs(vdom).Count == 0)
                throw new FortigateException($"Invalid vdom.  VDOM {vdom} not found.");

            logger.MethodExit(LogLevel.Debug);
        }

        public void Delete(string alias, string scope, string vdom)
        {
            logger.MethodEntry(LogLevel.Debug);

            Dictionary<string, string> parameters = new Dictionary<string, string>();

            bool multiVDOMEnv = GetVDOMs(string.Empty).Count > 1;

            CertificateScope certificateScope = ConvertToScope(scope);
            Certificate[] certificates = List(alias);
            if (certificates.Length == 0)
            {
                throw new FortigateException($"Certificate {alias} not found.");
            }

            if (ConvertToScope(certificates[0].range.ToLower()) == CertificateScope.global && multiVDOMEnv)
            {
                throw new FortigateException($"Alias {alias} is a globally scoped certificate.  Removal of globally scoped certificates is not supported in environments with multiple VDOMs");
            }

            parameters.Add("scope", ConvertToScope(scope).ToString());
            if (certificateScope == CertificateScope.vdom)
                parameters.Add("vdom", vdom);

            try
            {
                DeleteResource(delete_certificate_api + alias, parameters);
            }
            catch (Exception ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error deleting certificate {alias}: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        public void UpdateUsage(string alias, string path, string name, string mkey, string vdom)
        {
            logger.MethodEntry(LogLevel.Debug);
            UsageRequest request = new UsageRequest() { ClientCert = alias };

            var endpoint = "/api/v2/cmdb/" + path + "/" + name + "/" + mkey;

            var parameters = new Dictionary<String, String> { { "vdom", vdom } };

            try
            {
                PutAsJson(endpoint, request, parameters);
            }
            catch (Exception ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error updating usage for {alias}: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        public Usage Usage(string alias, int qtype, string vdom)
        {
            logger.MethodEntry(LogLevel.Debug);

            var parameters = new Dictionary<String, String>();
            parameters.Add("vdom", vdom);
            parameters.Add("mkey", alias);
            parameters.Add("qtypes", $"[{qtype.ToString()}]");

            try
            {
                var result = GetResource(cert_usage_api, parameters);
                var response = JsonConvert.DeserializeObject<FortigateResponse<Usage>>(result);
                return response.results;
            }
            catch (Exception ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error checking usage for {alias}: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        public string HttpsServerUsage()
        {
            logger.MethodEntry(LogLevel.Debug);

            try
            {
                var result = GetResource(https_usage_api, new Dictionary<String, String>());
                return JsonConvert.DeserializeObject<FortigateResponse<HttpsUsage>>(result).results.AdminServerCert;
            }
            catch (Exception ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error checking https bindings: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        public void UpdateHttpsServerUsage(string alias)
        {
            logger.MethodEntry(LogLevel.Debug);
            HttpUsageRequest request = new HttpUsageRequest() { AdminServerCert = new OriginKey() { QOriginKey = alias } };

            try
            {
                PutAsJson(https_usage_api, request, new Dictionary<string, string>());
            }
            catch (Exception ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error updating https server binding: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        public void Insert(string alias, string cert, string privateKey, bool overwrite, string scope, string password = null)
        {
            logger.MethodEntry(LogLevel.Debug);

            try
            {
                Certificate[] byAlias = List(alias);
                CertificateScope certificateScope = ConvertToScope(scope);
                List<VDOM> vdoms = new List<VDOM>();

                if (certificateScope == CertificateScope.vdom)
                    vdoms.Add(new VDOM() { name = VDOM });
                else
                    vdoms = GetVDOMs(string.Empty);

                if (vdoms.Count > 1 && certificateScope == CertificateScope.global)
                    throw new FortigateException($"Adding global certificates in environments with multiple VDOMs is not supported.  Only vdom scoped certificates can be added in environments with multiple vdoms.");

                if (overwrite)
                {
                    var newAlias = CreateNewAlias(alias);
                    logger.LogDebug($"Inserting alias:{newAlias}, VDOM:{VDOM}, scope:{scope}");
                    Insert(newAlias, cert, privateKey, certificateScope, password);

                    Usage existingUsage = null;

                    //if there is an existing record
                    if (byAlias.Length > 0)
                    {
                        Certificate certItem = byAlias[0];

                        bool existingHttpsUsage = HttpsServerUsage() == alias;

                        foreach (VDOM vdom in vdoms)
                        {
                            //check to see if it's in use
                            existingUsage = Usage(alias, certItem.q_type, vdom.name);

                            //if it's currently in use
                            if ((existingUsage != null && existingUsage.currently_using != null && existingUsage.currently_using.Length > 0) || existingHttpsUsage)
                            {
                                if (existingUsage != null && existingUsage.currently_using != null && existingUsage.currently_using.Length > 0)
                                {
                                    foreach (var existingUsing in existingUsage.currently_using)
                                    {
                                        logger.LogDebug($"Update binding for path/name/attribute {existingUsing.path}/{existingUsing.mkey}/{existingUsing.attribute} for new alias {newAlias}, VDOM {vdom.name}, scope {scope}");
                                        UpdateUsage(newAlias, existingUsing.path, existingUsing.name, existingUsing.mkey, vdom.name);
                                    }
                                }

                                if (existingHttpsUsage)
                                {
                                    UpdateHttpsServerUsage(newAlias);
                                }
                            }

                            logger.LogDebug($"Deleting alias: {alias}, VDOM {vdom.name}, scope {scope}");
                            Delete(alias, scope, vdom.name);
                        }
                    }
                }
                else
                {
                    if (byAlias.Length > 0)
                        throw new Exception($"Certificate {alias} already exists, but overwrite is set to false.  Try rescheduling job with overwrite set to true if you wish to replace this certificate.");

                    //no overwrite so we just try to insert
                    logger.LogDebug("Inserting alias: " + alias);
                    Insert(alias, cert, privateKey, certificateScope, password);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error inserting/replacing certificate {alias}: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        private void Insert(string alias, string cert, string privateKey, CertificateScope certificateScope, string password = null)
        {
            logger.MethodEntry(LogLevel.Debug);

            var cert_resource = new cmdb_certificate_resource()
            {
                certname = alias,
                key_file_content = privateKey,
                file_content = cert,
                scope = certificateScope.ToString(),
                vdom = VDOM,
                type = "regular"
            };

            try
            {
                PostAsJson(import_certificate_api, cert_resource);
            }
            catch (Exception ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error inserting certificate {alias}: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        public Certificate[] List(string mkey)
        {
            logger.MethodEntry(LogLevel.Debug);
            Certificate[] certificates = new List<Certificate>().ToArray();

            try
            {
                string endpoint = available_certificates;
                Dictionary<String, String> parameters = new Dictionary<string, string>();
                if (!string.IsNullOrEmpty(mkey))
                    parameters.Add("mkey", mkey);
                parameters.Add("vdom", VDOM);
                var result = GetResource(endpoint, parameters);
                certificates = JsonConvert.DeserializeObject<FortigateResponse<Certificate[]>>(result).results;
            }
            catch (Exception ex)
            {
                if (ex.GetType() != typeof(HttpRequestException) || ((HttpRequestException)ex).StatusCode != System.Net.HttpStatusCode.NotFound)
                {
                    logger.LogError(FortigateException.FlattenExceptionMessages(ex, "Error retrieving certificate list: "));
                    throw;
                }
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }

            return certificates;
        }

        public string DownloadFileAsString(string mkey, string type, out bool isError)
        {
            logger.MethodEntry(LogLevel.Debug);

            isError = false;
            var parameters = new Dictionary<String, String>();
            parameters.Add("mkey", mkey);
            parameters.Add("type", type);
            parameters.Add("vdom", VDOM);

            string content = string.Empty;

            try
            {
                var response = client.GetAsync(GetUrl(download_certificate, parameters)).GetAwaiter().GetResult();
                content = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    throw new Exception($"Error retrieving certificate {mkey}: {content}");
            }
            catch (Exception ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error retrieving downloading file {mkey}: "));
                isError = true;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }

            return content;
        }

        private List<VDOM> GetVDOMs(string vdom)
        {
            logger.MethodEntry(LogLevel.Debug);
            string param = string.IsNullOrEmpty(vdom) ? string.Empty : ("/" + vdom);

            List<VDOM> vdoms = new List<VDOM>();

            try
            {
                var response = client.GetAsync(GetUrl(get_vdom_api + param, null)).GetAwaiter().GetResult();
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return vdoms;
                if (!response.IsSuccessStatusCode)
                    throw new FortigateException($"Error retrieving VDOMs.  Status={response.StatusCode.ToString()}, Error={response.Content} {response.ReasonPhrase}");
                
                VDOMResult result = JsonConvert.DeserializeObject<VDOMResult>(response.Content.ReadAsStringAsync().Result);

                if (result.matched_count > 0)
                {
                    vdoms = result.results.ToList();
                }

                return vdoms;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        private String PostAsJson(string endpoint, cmdb_certificate_resource obj)
        {
            logger.MethodEntry(LogLevel.Debug);

            var url = GetUrl(endpoint);
            var stringContent = new StringContent(JsonConvert.SerializeObject(obj), Encoding.UTF8, "application/json");
            stringContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            try
            {
                HttpResponseMessage responseMessage = client.PostAsync(url, stringContent).GetAwaiter().GetResult();
                var content = responseMessage.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!responseMessage.IsSuccessStatusCode)
                    throw new Exception($"Error adding certificate {obj.certname}: {content}");

                return responseMessage.StatusCode.ToString();
            }
            catch (HttpRequestException ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, "Error performing POST: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        private void DeleteResource(string endpoint, Dictionary<String, String> additionalParams = null)
        {
            logger.MethodEntry(LogLevel.Debug);

            try
            {
                HttpResponseMessage responseMessage = client.DeleteAsync(GetUrl(endpoint, additionalParams)).GetAwaiter().GetResult();
                string content = responseMessage.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!responseMessage.IsSuccessStatusCode)
                    throw new Exception($"Error removing certificate: {content}");
            }
            catch (HttpRequestException ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, "Error performing DELETE: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        private void PutAsJson(string endpoint, Object obj, Dictionary<String, String> additionalParams = null)
        {
            logger.MethodEntry(LogLevel.Debug);

            var stringContent = new StringContent(JsonConvert.SerializeObject(obj), Encoding.UTF8, "application/json");
            stringContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            try
            {
                HttpResponseMessage responseMessage = client.PutAsync(GetUrl(endpoint, additionalParams), stringContent).GetAwaiter().GetResult();
                string content = responseMessage.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!responseMessage.IsSuccessStatusCode)
                    throw new Exception(content);
            }
            catch (HttpRequestException ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, "Error performing PUT: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        private String GetUrl(string endpoint, Dictionary<String, String> additionalParams = null)
        {
            logger.MethodEntry(LogLevel.Debug);
            logger.MethodExit(LogLevel.Debug);

            return AddQueryParams("https://" + FortigateHost + endpoint, additionalParams);
        }

        private String AddQueryParams(string endpoint, Dictionary<String, String> additionalParams = null)
        {
            logger.MethodEntry(LogLevel.Debug);

            var parameters = new Dictionary<String, String>();
            if (additionalParams != null)
            {
                foreach (var additionalParam in additionalParams)
                {
                    parameters.Add(additionalParam.Key, additionalParam.Value);
                }
            }

            var queryString = endpoint + "?" + string.Join("&", parameters.Select(kvp => $"{HttpUtility.UrlEncode(kvp.Key)}={HttpUtility.UrlEncode(kvp.Value)}"));
            logger.MethodExit(LogLevel.Debug);

            return queryString;
        }

        private string GetResource(string endpoint, Dictionary<String, String> additionalParams = null)
        {
            logger.MethodEntry(LogLevel.Debug);

            try
            {
                return client.GetStringAsync(GetUrl(endpoint, additionalParams)).GetAwaiter().GetResult();
            }
            catch (HttpRequestException ex)
            {
                logger.LogError(FortigateException.FlattenExceptionMessages(ex, $"Error performing get resource: "));
                throw;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }

        private string CreateNewAlias(string alias)
        {
            logger.MethodEntry(LogLevel.Debug);

            string suffix = $"--{DateTime.Now.Ticks.ToString("X8")}";
            int suffixIdx = alias.IndexOf("--");
            string newAlias = suffixIdx == -1 ? alias : alias.Substring(0, suffixIdx);

            int aliasLengthOver = alias.Length + suffix.Length - 25;
            if (aliasLengthOver > 0)
            {
                alias = alias.Substring(0, alias.Length - aliasLengthOver);
            }
            string rtnAlias = alias + suffix;

            logger.MethodExit(LogLevel.Debug);
            return rtnAlias;
        }

        private CertificateScope ConvertToScope(string scope)
        {
            logger.MethodEntry(LogLevel.Debug);

            CertificateScope result = CertificateScope.vdom;

            try
            {
                if (!Enum.TryParse(scope.ToLower(), true, out result))
                {
                    logger.LogWarning($"Unknown certificate scope {scope}.  Defaulting to vdom.");
                    return CertificateScope.vdom;
                }

                return result;
            }
            finally
            {
                logger.MethodExit(LogLevel.Debug);
            }
        }
    }
}
