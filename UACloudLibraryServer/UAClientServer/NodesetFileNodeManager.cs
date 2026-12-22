/* ========================================================================
 * Copyright (c) 2005-2025 The OPC Foundation, Inc. All rights reserved.
 *
 * OPC Foundation MIT License 1.00
 *
 * Permission is hereby granted, free of charge, to any person
 * obtaining a copy of this software and associated documentation
 * files (the "Software"), to deal in the Software without
 * restriction, including without limitation the rights to use,
 * copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the
 * Software is furnished to do so, subject to the following
 * conditions:
 *
 * The above copyright notice and this permission notice shall be
 * included in all copies or substantial portions of the Software.
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
 * EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES
 * OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
 * NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT
 * HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
 * WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
 * FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR
 * OTHER DEALINGS IN THE SOFTWARE.
 *
 * The complete license agreement can be found here:
 * http://opcfoundation.org/License/MIT/1.00/
 * ======================================================================*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Export;
using Opc.Ua.Server;

namespace Opc.Ua.Cloud.Library
{
    public class NodesetFileNodeManager : AsyncCustomNodeManager
    {
        public NodesetFileNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        : base(server, configuration)
        {
            NamespaceUris = new List<string>();
        }

        public override ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences, CancellationToken cancellationToken = default)
        {
            if (!externalReferences.ContainsKey(ObjectIds.ObjectsFolder))
            {
                externalReferences[ObjectIds.ObjectsFolder] = new List<IReference>();
            }

            return ValueTask.CompletedTask;
        }

        // Not safe for concurrent calls: a nodeset must be loaded by one caller at a time, before
        // clients connect. UAClient does both under its session lock.
        public async Task AddNamespaceAsync(string nodesetXml)
        {
            if (!string.IsNullOrEmpty(nodesetXml))
            {
                using (Stream stream = new MemoryStream(Encoding.UTF8.GetBytes(nodesetXml)))
                {
                    UANodeSet nodeSet = UANodeSet.Read(stream);

                    if ((nodeSet.NamespaceUris != null) && (nodeSet.NamespaceUris.Length > 0))
                    {
                        List<string> newNamespaceUris = nodeSet.NamespaceUris.ToList();
                        List<string> existingNamespaceUris = NamespaceUris.ToList();

                        foreach (string ns in newNamespaceUris)
                        {
                            if (!existingNamespaceUris.Contains(ns))
                            {
                                existingNamespaceUris.Add(ns);

                                // update the table used by this NodeManager
                                SetNamespaces(existingNamespaceUris.ToArray());

                                // register the new URI with the MasterNodeManager
                                await Server.NodeManager.RegisterNamespaceManagerAsync(ns, this).ConfigureAwait(false);
                            }
                        }
                    }
                }
            }
        }

        public async Task AddNodesAndValuesAsync(string nodesetXml, string values)
        {
            if (!string.IsNullOrEmpty(nodesetXml))
            {
                using (Stream stream = new MemoryStream(Encoding.UTF8.GetBytes(nodesetXml)))
                {
                    // import nodes
                    UANodeSet nodeSet = UANodeSet.Read(stream);
                    NodeStateCollection predefinedNodes = new NodeStateCollection();
                    nodeSet.Import(SystemContext, predefinedNodes);

                    // add nodes
                    for (int i = 0; i < predefinedNodes.Count; i++)
                    {
                        try
                        {
                            // This server exists to let the nodeset owner edit design-time values, so
                            // every imported variable must accept writes regardless of the (default
                            // read-only) AccessLevel declared in the nodeset XML.
                            if (predefinedNodes[i] is BaseVariableState variable)
                            {
                                variable.AccessLevel |= AccessLevels.CurrentWrite;
                                variable.UserAccessLevel |= AccessLevels.CurrentWrite;
                            }

                            await AddPredefinedNodeAsync(SystemContext, predefinedNodes[i], PredefinedNodeRegistration.TopLevel).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(ex.Message, ex);
                        }
                    }

                    // Some nodesets declare a parent/child link only on the child (an inverse
                    // HasProperty/HasComponent pointing at the parent). Forward browsing from the
                    // parent would then find nothing, so add the missing forward reference.
                    AddMissingForwardReferences(SystemContext, predefinedNodes, Find);

                    // add references for our top-level nodes to the objects folder
                    (_, IAsyncNodeManager objectsFolderNodeManager) = await Server.NodeManager.GetManagerHandleAsync(ObjectIds.ObjectsFolder).ConfigureAwait(false);
                    string namespaceUri = nodeSet.NamespaceUris[0];

                    // A reference type may be written as an alias ("Organizes", or any name the file
                    // defines in <Aliases>) or as the numeric NodeId ("i=35"); accept all of them.
                    HashSet<string> organizesNames = new(StringComparer.Ordinal) { "Organizes", ReferenceTypeIds.Organizes.ToString() };
                    if (nodeSet.Aliases != null)
                    {
                        foreach (NodeIdAlias alias in nodeSet.Aliases)
                        {
                            if (alias.Value == ReferenceTypeIds.Organizes.ToString())
                            {
                                organizesNames.Add(alias.Alias);
                            }
                        }
                    }

                    foreach (UANode node in nodeSet.Items)
                    {
                        if (node is UAObject uAObject)
                        {
                            if ((uAObject.ParentNodeId == ObjectIds.ObjectsFolder.ToString())
                             || (uAObject.References?.Any(r => organizesNames.Contains(r.ReferenceType) && (r.Value == ObjectIds.ObjectsFolder.ToString())) == true))
                            {
                                if ((node.DisplayName != null) && (node.DisplayName.Length > 0))
                                {
                                    List<IReference> references = new() {
                                        new NodeStateReference(
                                            ReferenceTypeIds.Organizes,
                                            false,
                                            NodeId.Parse(uAObject.NodeId).WithNamespaceIndex(
                                            (ushort)Server.NamespaceUris.GetIndex(namespaceUri))
                                        )
                                    };

                                    Dictionary<NodeId, IList<IReference>> dictionary = new() {
                                        { ObjectIds.ObjectsFolder, references }
                                    };

                                    await objectsFolderNodeManager.AddReferencesAsync(dictionary).ConfigureAwait(false);
                                }
                            }
                        }
                    }

                    // patch the values from our values file
                    try
                    {
                        if (!string.IsNullOrEmpty(values))
                        {
                            // Parse as a JSON document rather than a Dictionary<string,string>: the
                            // values file may carry a reserved "controlledElements" object (the per-DPP
                            // access map), which is not a node value and must be skipped here.
                            using JsonDocument keyvalues = JsonDocument.Parse(values);
                            if (keyvalues.RootElement.ValueKind == JsonValueKind.Object)
                            {
                                foreach (JsonProperty pair in keyvalues.RootElement.EnumerateObject())
                                {
                                    // Skip the reserved access-control mapping: it is not a node value.
                                    if (string.Equals(pair.Name, DppControlledElements.PropertyName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        continue;
                                    }

                                    // Values files legitimately carry primitives as JSON scalars
                                    // ({ "node": 42 }, { "node": true }), not just strings. Filtering
                                    // to JsonValueKind.String alone would silently drop those and
                                    // leave the variable uninitialised, so coerce each primitive to
                                    // its wire string the way the previous Dictionary<string,string>
                                    // deserialization did.
                                    if (!TryGetWireValue(pair.Value, out string wireValue))
                                    {
                                        continue;
                                    }

                                    NodeId nodeId;
                                    if (pair.Name.StartsWith("nsu=", StringComparison.Ordinal))
                                    {
                                        nodeId = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(pair.Name), Server.NamespaceUris);
                                    }
                                    else
                                    {
                                        nodeId = NodeId.Parse(pair.Name).WithNamespaceIndex((ushort)Server.NamespaceUris.GetIndex(namespaceUri));
                                    }

                                    if (Find(nodeId) is BaseVariableState variable)
                                    {
                                        variable.Value = new Variant(wireValue);
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Error parsing values JSON. Skipping values patching:" + ex.Message);
                    }
                }
            }
        }

        /// <summary>
        /// For every inverse reference declared by an imported node whose target is a node held by
        /// this manager, adds the matching forward reference on that target when it is missing.
        /// </summary>
        /// <returns>The number of forward references added.</returns>
        internal static int AddMissingForwardReferences(ISystemContext context, IEnumerable<NodeState> nodes, Func<NodeId, NodeState> findNode)
        {
            List<NodeState> allNodes = new();
            foreach (NodeState node in nodes)
            {
                CollectNodes(context, node, allNodes);
            }

            int added = 0;
            foreach (NodeState node in allNodes)
            {
                List<IReference> references = new();
                node.GetReferences(context, references);

                foreach (IReference reference in references)
                {
                    if (!reference.IsInverse || reference.TargetId.IsNull || reference.TargetId.IsAbsolute)
                    {
                        continue;
                    }

                    NodeState target = findNode((NodeId)reference.TargetId);
                    if ((target == null) || IsChildOf(context, target, node.NodeId))
                    {
                        continue;
                    }

                    if (target.AddReferenceIfMissing(reference.ReferenceTypeId, false, node.NodeId))
                    {
                        added++;
                    }
                }
            }

            return added;
        }

        private static void CollectNodes(ISystemContext context, NodeState node, List<NodeState> allNodes)
        {
            allNodes.Add(node);

            List<BaseInstanceState> children = new();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                CollectNodes(context, child, allNodes);
            }
        }

        private static bool IsChildOf(ISystemContext context, NodeState parent, NodeId childId)
        {
            List<BaseInstanceState> children = new();
            parent.GetChildren(context, children);
            return children.Any(c => c.NodeId == childId);
        }

        /// <summary>
        /// Converts a values-JSON entry to the wire string used to seed a variable, matching the
        /// behaviour of the original <c>Dictionary&lt;string, string&gt;</c> deserialization.
        /// </summary>
        /// <remarks>
        /// Strings pass through unchanged. Numbers and booleans are emitted as their raw JSON text,
        /// so <c>42</c> and <c>true</c> seed the variable rather than being discarded. Structural
        /// values (objects and arrays) and nulls are rejected: they are not scalar node values, and
        /// the reserved access mapping is the only object a values file is expected to contain.
        /// </remarks>
        internal static bool TryGetWireValue(JsonElement element, out string wireValue)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    wireValue = element.GetString();
                    return wireValue is not null;

                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    // GetRawText preserves the author's formatting (including significant leading
                    // or trailing zeros) instead of round-tripping through a numeric type.
                    wireValue = element.GetRawText();
                    return true;

                default:
                    wireValue = null;
                    return false;
            }
        }
    }
}
