using UnityEngine;

namespace DFB.Fortress
{
    // The forward leg folds clear of the nose guns before the trunnion slides.
    public sealed class FortressGearTravel : MonoBehaviour
    {
        [SerializeField] private Transform hinge;
        [SerializeField] private Vector3 motion;
        [SerializeField] private Vector3 origin;
        [SerializeField] private Vector3 vertical;
        internal void Configure(Transform target, Vector3 fullMotion, Vector3 localUp)
        { hinge=target;motion=fullMotion;origin=target.localPosition;vertical=Vector3.Project(fullMotion,localUp); }
        private void LateUpdate()
        {
            if(hinge==null)return;
            float t=Mathf.Clamp01(Mathf.DeltaAngle(0,hinge.localEulerAngles.x)/94f);
            float slide=Mathf.SmoothStep(0,1,Mathf.InverseLerp(.72f,1,t));
            // motion is expressed in the native hinge's basis. Split the aircraft
            // vertical component from its axial slide using the configured basis.
            hinge.localPosition=origin+vertical*t+(motion-vertical)*slide;
        }
    }
}
