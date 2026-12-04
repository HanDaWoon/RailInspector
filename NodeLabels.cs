using System.Collections.Generic;
using Colossal.UI.Binding;
using Game.Net;
using Game.Rendering;
using Newtonsoft.Json;
using Unity.Entities;
using UnityEngine;

namespace RailInspector
{
    public sealed partial class InspectionSystem
    {
        struct NodeLabel
        {
            public int id;
            // Coordinates in hundredths of one percent of the game viewport.
            public int x, y;
        }

        ValueBinding<string> nodeLabels;
        CameraUpdateSystem labelCameras;
        readonly List<NodeLabel> projectedNodes = new List<NodeLabel>(4);
        readonly List<NodeLabel> publishedNodes = new List<NodeLabel>(4);

        void SetupNodeLabels()
        {
            AddBinding(nodeLabels = new ValueBinding<string>(Group, "nodeLabels", "[]"));
        }

        void ClearNodeLabels()
        {
            publishedNodes.Clear();
            nodeLabels.Update("[]");
        }

        static bool TryProjectNode(int id, Vector3 viewportPoint, Rect viewport, out NodeLabel label)
        {
            label = default(NodeLabel);
            if (viewportPoint.z <= 0 || viewportPoint.x < 0 || viewportPoint.x > 1 ||
                viewportPoint.y < 0 || viewportPoint.y > 1) return false;
            label.id = id;
            label.x = Mathf.RoundToInt(10000 * (viewport.x + viewportPoint.x * viewport.width));
            label.y = Mathf.RoundToInt(10000 * (1 - viewport.y - viewportPoint.y * viewport.height));
            return true;
        }

        void UpdateNodeLabels()
        {
            projectedNodes.Clear();
            foreach (Entity node in SelectedMarkerNodes())
            {
                if (!Live<Node>(node)) continue;
                if (labelCameras == null) labelCameras = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
                var camera = labelCameras.activeCamera;
                if (camera == null) break;
                var point = camera.WorldToViewportPoint(EntityManager.GetComponentData<Node>(node).m_Position);
                if (TryProjectNode(node.Index, point, camera.rect, out var label)) projectedNodes.Add(label);
            }

            if (projectedNodes.Count == publishedNodes.Count)
            {
                int i = 0;
                while (i < projectedNodes.Count && projectedNodes[i].id == publishedNodes[i].id &&
                    projectedNodes[i].x == publishedNodes[i].x && projectedNodes[i].y == publishedNodes[i].y) i++;
                if (i == projectedNodes.Count) return;
            }
            nodeLabels.Update(JsonConvert.SerializeObject(projectedNodes));
            publishedNodes.Clear();
            publishedNodes.AddRange(projectedNodes);
        }
    }
}
