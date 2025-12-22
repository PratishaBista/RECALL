const scene = new THREE.Scene();

/* 
PerspectiveCamera( fov : Number, aspect : Number, near : Number, far : Number )
fov: Camera frustum vertical field of view.
aspect: Camera frustum aspect ratio.
near: Camera frustum near plane.
far: Camera frustum far plane.
*/
const camera = new THREE.PerspectiveCamera(
  75,
  window.innerWidth / window.innerHeight,
  0.1,
  1000
);

/*
renderer: THREE.WebGLRenderer
Creates a WebGL renderer.
sets the size of the rendering window to the full window size
appends the renderer's canvas element to the document body
*/
const renderer = new THREE.WebGLRenderer();
renderer.setSize(window.innerWidth, window.innerHeight);
document.body.appendChild(renderer.domElement);

/* 
this creates a simple cube geometry with a basic green material and adds it to the scene.
just for the demo purpose
*/
const geometry = new THREE.BoxGeometry();
const material = new THREE.MeshBasicMaterial({ color: 0x00ff00 });
const cube = new THREE.Mesh(geometry, material);
scene.add(cube);

// move the camera away from the origin along the z-axis by 5 units
camera.position.z = 5;

// to see the cube rotating, a simple animation loop is created
function animate() {
  requestAnimationFrame(animate);

  cube.rotation.x += 0.01;
  cube.rotation.y += 0.01;

  renderer.render(scene, camera);
}

animate();
